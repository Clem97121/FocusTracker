// Хмарний «мозок» асистента FocusTracker (Supabase Edge Function, Deno).
//
// Будять її сама база (розклад і тригер застосунок налаштовує сам):
//   {"reason":"tick"} — pg_cron раз на 5 хвилин: план після пробудження, перевірки, підсумок перед сном;
//   {"reason":"chat"} — тригер на нове повідомлення користувача в ft_assistant_messages.
// Виклик без правильного заголовка x-ft-secret (ft_assistant_state.cron_secret) відхиляється.
//
// Секрети функції: GEMINI_API_KEY або ANTHROPIC_API_KEY (задає користувач, залежно від обраної моделі),
// SUPABASE_DB_URL (дає Supabase),
// FIREBASE_SERVICE_ACCOUNT (необов'язковий: push на телефони, див. push.ts).

import Anthropic from "npm:@anthropic-ai/sdk@0.128.0";
import type {
  BetaContentBlockParam,
  BetaMessage,
  BetaMessageParam,
  BetaTextBlockParam,
  BetaTool,
  BetaToolResultBlockParam,
  MessageCreateParamsNonStreaming,
} from "npm:@anthropic-ai/sdk@0.128.0/resources/beta/messages/messages";
import postgres from "npm:postgres@3.4.9";
import { createGemini, isGemini } from "./gemini.ts";
import { pushMessage } from "./push.ts";
import {
  PUSH_EVERYWHERE_AFTER, describeEscalation, measureEscalation, measureWaiting,
} from "./escalation.ts";
import type { Escalation } from "./escalation.ts";
import { describeRestrictions, entityTools, executeEntityTool } from "./entities.ts";
import {
  GROWTH_TASK, PLAN_TASKS, describeGrowth, ensureGrowthSchema, executeGrowthTool, growthDue, growthTools, maintainGrowth, markGrowthReviewed,
} from "./growth.ts";
import { classifyDue, classifyNewPrograms, ensureProgramsSchema, executeProgramTool, programTools } from "./programs.ts";
import { describeReceipts, executeReceiptTool, receiptTools } from "./receipts.ts";
import { executeWebTool, webTools } from "./web.ts";
import { bodyTools, describeBody, ensureBodySchema, executeBodyTool, refreshSleepNights } from "./body.ts";
import { localAt, localParts, typicalBedtime, typicalWake, type UserDay, userDay } from "./day.ts";
import { indexMemory } from "./semantic.ts";
import { cleanupPlaces, describePlaces, executePlaceTool, placeTools } from "./places.ts";
import { describeScreens, describeScreensRecent, ensureScreensSchema } from "./screens.ts";
import { describeVoiceRecent, ensureVoiceSchema } from "./voice.ts";
import { describeLongTerm, ensureHistorySchema, executeHistoryTool, historyTools, refreshDays, summarizeNext, summaryDue } from "./history.ts";
import {
  AUDIT_PLAN_TASK, AUDIT_REVIEW_TASK, RECENT_KEEP_HOURS, TIMELINE_MARK, auditTools, dayBounds, dayTimeline, describeAudit,
  ensureAuditSchema, executeAuditTool, hasSuspicious,
} from "./audit.ts";
import { CONSOLIDATE_TASK, RECONCILE_TASK, describeMemory, ensureMemorySchema, executeMemoryTool, journalTool, memoryTools } from "./memory.ts";

// Від імені асистента пишуться задачі в ft_entities (updated_by). Пристрої завантажують
// рядки з updated_by ≠ свого id, тож задача з'являється на всіх.
const CLOUD_ASSISTANT_ID = "00000000-0000-4000-8000-0000a5515700";
const FOCUS_TRACKER_APP = "focustracker.app";
const MAX_FOCUS_MINUTES = 180;
const ACTIVE_WINDOW_MINUTES = 10;
const MAX_TOOL_ROUNDS = 6;
const MAX_IMAGES_IN_CHAT = 2;
// Після вечірнього підсумку (пізно вночі) перевіряємо лише правила і рідше
const OFF_HOURS_CHECK_MINUTES = 30;
// Вечірній підсумок — за стільки хвилин до звичного часу сну (медіана за ~2 тижні, див. typicalBedtime)
const REVIEW_BEFORE_BED_MINUTES = 45;
// Якщо звичного часу сну ще не видно — вважаємо, що лягає о 01:00
const DEFAULT_BEDTIME_MINUTE = 1440 + 60;
// Підсумок не раніше, ніж через стільки годин після пробудження
const MIN_DAY_HOURS_FOR_REVIEW = 6;

const sql = postgres(Deno.env.get("SUPABASE_DB_URL")!, { max: 3, prepare: false });
const anthropic = new Anthropic(); // ключ — з ANTHROPIC_API_KEY

type Kind = "check" | "offhours" | "plan" | "review" | "chat" | "consolidate" | "reconcile" | "growth";

interface Settings {
  goals: string;
  rules: string;
  checkMinutes: number;
  mayStartFocus: boolean;
  model: string;
  enabled: boolean;
  timeZone: string;
  name: string;
  // Нові цілі й правила, які набудуть сили завтра (див. effectiveRules)
  pending?: { goals: string; rules: string };
}

interface Presence {
  device_id: string;
  name: string;
  last_input_at: Date | null;
  foreground_app: string | null;
}

// ===================== HTTP =====================

Deno.serve(async (req) => {
  if (req.method !== "POST") return new Response("method not allowed", { status: 405 });

  const [state] = await sql`select cron_secret::text as secret from public.ft_assistant_state where id = 1`;
  const secret = req.headers.get("x-ft-secret") ?? "";
  if (!state || !safeEqual(secret, state.secret)) return new Response("unauthorized", { status: 401 });

  const body = await req.json().catch(() => ({}));
  const reason = body?.reason;
  if (reason !== "tick" && reason !== "chat") return new Response("unknown reason", { status: 400 });

  try {
    const result = reason === "tick" ? await tick() : await chatRequest();
    await sql`update public.ft_assistant_state set last_run_at = now() where id = 1`;
    return Response.json({ ok: true, result });
  } catch (e) {
    await logError(e);
    return Response.json({ ok: false, error: errorText(e) }, { status: 500 });
  }
});

function safeEqual(a: string, b: string): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return diff === 0;
}

function errorText(e: unknown): string {
  if (e instanceof Anthropic.APIError) return `Claude API ${e.status ?? ""}: ${e.message}`;
  return e instanceof Error ? e.message : String(e);
}

async function logError(e: unknown) {
  console.error(e);
  try {
    await sql`update public.ft_assistant_state set last_error = ${errorText(e)}, last_run_at = now() where id = 1`;
  } catch (inner) {
    console.error(inner);
  }
}

// ===================== Черга =====================
// Одночасно працює лише один виклик (оренда busy_until у ft_assistant_state).
// Хто тримає оренду, перед звільненням відповідає на всі нові повідомлення чату,
// тож виклик чату, що не отримав оренди, може спокійно завершитись.

async function acquire(): Promise<boolean> {
  const rows = await sql`
    update public.ft_assistant_state set busy_until = now() + interval '170 seconds'
    where id = 1 and (busy_until is null or busy_until < now())
    returning id`;
  return rows.length > 0;
}

async function release() {
  await sql`update public.ft_assistant_state set busy_until = null where id = 1`;
}

async function hasPendingChat(): Promise<boolean> {
  const rows = await sql`select 1 from public.ft_assistant_messages where status = 'pending' limit 1`;
  return rows.length > 0;
}

// Виконує work під орендою, потім відповідає на повідомлення, що прийшли тим часом
async function exclusive<T>(work: () => Promise<T>): Promise<T | "busy"> {
  if (!(await acquire())) return "busy";
  let result: T;
  try {
    result = await work();
  } finally {
    // Навіть якщо перевірка впала, на питання в чаті відповідаємо
    try {
      await answerPendingChat();
    } finally {
      await release();
    }
  }
  // Повідомлення могло прийти, поки ми звільняли оренду, а його виклик уже пішов ні з чим
  while (await hasPendingChat()) {
    if (!(await acquire())) break;
    try {
      await answerPendingChat();
    } finally {
      await release();
    }
  }
  return result;
}

// ===================== tick =====================

async function tick(): Promise<string> {
  const outcome = await exclusive(async () => {
    // Вікна з ПК тримаємо до ранку наступного дня: з них хронологія дня (audit.ts)
    await sql`delete from public.ft_recent_activity where at < now() - make_interval(hours => ${RECENT_KEEP_HOURS})`;

    const settings = await loadSettings();
    if (!settings?.enabled) return "disabled";
    await ensureMemorySchema(sql);
    await ensureProgramsSchema(sql);
    await ensureBodySchema(sql);
    await ensureAuditSchema(sql);
    await cleanupPlaces(sql).catch((e) => console.error("місця", e));
    // Фокус, увімкнений лише за мовчання (стара ескалація), знімаємо: за це блокувати не можна
    const [silent] = await sql`
      update public.ft_focus set until = null, apps = '{}', updated_at = now()
      where id = 1 and until > now() and reason ~* 'без відповіді' and reason ~* '(нагадуван|писав)'
      returning id`;
    if (silent) {
      await sql`insert into public.ft_assistant_messages (role, kind, text, status) values ('assistant', 'chat',
        ${"Зняв фокус-режим: його ввімкнуло лише те, що ти не відповів на нагадування, а за мовчання я більше не блокую. Відпочивай."}, 'done')`;
    }

    const now = new Date();
    // День користувача — від пробудження (див. day.ts)
    const day = await userDay(sql, settings.timeZone, 14);
    const today = day.day;
    // Цифри завершених днів для довгострокової пам'яті: лише SQL, раз на годину (history.ts)
    await refreshDays(sql, settings.timeZone, today);
    // Сон останніх ночей для статистики — щотику, щоб з'являвся одразу після пробудження (body.ts)
    await refreshSleepNights(sql, settings.timeZone).catch((e) => console.error("сон", e));
    // Вектори для пошуку за змістом (semantic.ts); збій ембедінгів не повинен зупиняти Коуча
    await indexMemory(sql).catch((e) => console.error("ембедінги", e));
    // Знімки екрана з ПК: модель описує їх текстом, картинки стираються (screens.ts)
    await ensureScreensSchema(sql);
    await describeScreens(sql, settings.model || "claude-opus-5-5", create).catch((e) => console.error("знімки екрана", e));
    // Почуте мікрофоном ПК (режим «усе»): лише текст, 7 днів (voice.ts)
    await ensureVoiceSchema(sql).catch((e) => console.error("голос", e));
    const [state] = await sql`
      select plan_date::text as plan_date, review_date::text as review_date, last_check_at,
             consolidated_date is null or consolidated_date <= ${today}::date - 7 as consolidate_due,
             goals_reconciled, review_requested::text as review_requested
      from public.ft_assistant_state where id = 1`;
    const active = await activeDevice();

    // Цілі змінились (або ще ні разу не звірялись) — одразу прибираємо з профілю застаріле,
    // інакше Коуч і далі нагадує про цілі, які користувач уже прибрав
    const goals = (await effectiveRules(settings, today)).goals;
    if (state.goals_reconciled !== goals) {
      await sql`update public.ft_assistant_state set goals_reconciled = ${goals} where id = 1`;
      await run("reconcile", settings, active);
      return "reconcile";
    }

    // Навички й задачі без моделі: вето, автовиконання за часом у програмах, досвід, прострочені (growth.ts)
    await ensureGrowthSchema(sql);
    const done = await maintainGrowth(sql, settings.timeZone, today).catch((e) => (console.error("задачі", e), [] as string[]));
    if (done.length > 0) {
      await sql`insert into public.ft_assistant_messages (role, kind, text, status) values ('assistant', 'chat', ${done.join("\n")}, 'done')`;
    }
    // Дерево навичок під цілі: одразу після зміни цілей і раз на тиждень — перед ранковим планом,
    // щоб у плані вже були потрібні навички для задач
    if (await growthDue(sql, goals)) {
      await markGrowthReviewed(sql, goals);
      await run("growth", settings, active);
      return "growth";
    }

    // План — одразу після пробудження (day.ts бачить кінець нічної перерви). Якщо сну не видно
    // (день почався «за замовчуванням» о FALLBACK_HOUR) — коли він уперше за пристроєм.
    const awake = day.source !== "fallback";
    if (state.plan_date !== today && state.review_date !== today && (awake || active)) {
      await sql`update public.ft_assistant_state set plan_date = ${today}::date, last_check_at = now() where id = 1`;
      await run("plan", settings, active);
      return "plan";
    }
    const sinceCheck = state.last_check_at ? (now.getTime() - new Date(state.last_check_at).getTime()) / 60000 : Infinity;
    // Фіксованих «продуктивних годин» немає: весь його день від пробудження до вечірнього підсумку —
    // звичайні перевірки кожні checkMinutes; що доречно в яку годину, модель вирішує сама з його ритму
    // (пробудження, звичний сон, історія — див. describeNow). Після підсумку — лише правила й рідше.
    const daytime = state.review_date !== today;
    // Підсумок — перед звичним часом сну (він лягає після півночі, тож не фіксована година) або одразу,
    // коли він сам попрощався на ніч (інструмент good_night у чаті)
    const reviewDue = daytime &&
      (state.review_requested === today || reviewTimeReached(day, now, settings.timeZone));
    const checkDue = active && (daytime || !!settings.rules.trim()) &&
      sinceCheck >= (daytime ? settings.checkMinutes : Math.max(settings.checkMinutes, OFF_HOURS_CHECK_MINUTES)) - 1;
    // Грає, поки чекає на Claude чи деплой (або сам так сказав) — перевірку пропускаємо зовсім:
    // ні нагадувань, ні ескалації, ні примусового фокусу (escalation.ts, measureWaiting)
    if (checkDue && !reviewDue) {
      const waiting = await measureWaiting(sql);
      if (waiting.waiting) {
        await sql`update public.ft_assistant_state set last_check_at = now() where id = 1`;
        console.log("перевірку пропущено:", waiting.reason);
        return "waiting";
      }
    }
    if (reviewDue) {
      await sql`update public.ft_assistant_state set review_date = ${today}::date where id = 1`;
      await run("review", settings, active);
      return "review";
    }
    if (checkDue && daytime) {
      await sql`update public.ft_assistant_state set last_check_at = now() where id = 1`;
      await run("check", settings, active);
      return "check";
    }
    // Після підсумку правила користувача теж діють (напр. «не грати, доки немає 3 годин
    // продуктивного часу»), а грає він саме вночі
    if (checkDue) {
      await sql`update public.ft_assistant_state set last_check_at = now() where id = 1`;
      await run("offhours", settings, active);
      return "offhours";
    }
    // Раз на тиждень, після вечірнього підсумку — переробка пам'яті
    if (state.review_date === today && state.consolidate_due) {
      await sql`update public.ft_assistant_state set consolidated_date = ${today}::date where id = 1`;
      await run("consolidate", settings, active);
      return "consolidate";
    }
    // Коли більше нічого робити — підсумок завершеного тижня, місяця чи року для довгострокової пам'яті
    if (await summaryDue(sql, today)) {
      const period = await summarizeNext(sql, settings.model || "claude-opus-5-5", goals, create, today);
      return `summary ${period ?? "-"}`;
    }
    // Коли більше нічого робити — розкласти нові програми за категоріями й сховати службові
    if (await classifyDue(sql)) {
      const report = await classifyNewPrograms(sql, settings.model || "claude-opus-5-5", goals, create);
      // Без push: лише в чаті, щоб користувач міг виправити
      if (report) await sql`insert into public.ft_assistant_messages (role, kind, text, status) values ('assistant', 'chat', ${report}, 'done')`;
      return "classify";
    }
    return "idle";
  });
  return String(outcome);
}

function reviewTimeReached(day: UserDay, now: Date, tz: string): boolean {
  const bed = typicalBedtime(day) ?? DEFAULT_BEDTIME_MINUTE;
  const startMinute = Number(day.start.slice(11, 13)) * 60 + Number(day.start.slice(14, 16));
  const at = [
    localAt(day.day, bed - REVIEW_BEFORE_BED_MINUTES),
    localAt(day.start.slice(0, 10), startMinute + MIN_DAY_HOURS_FOR_REVIEW * 60),
  ].sort().at(-1)!;
  return localParts(now, tz).iso >= at;
}

// ===================== chat =====================

async function chatRequest(): Promise<string> {
  const outcome = await exclusive(() => Promise.resolve("chat"));
  return String(outcome);
}

async function answerPendingChat() {
  const pending = await sql`
    select id, kind from public.ft_assistant_messages where status = 'pending' order by id`;
  if (pending.length === 0) return;
  const ids = pending.map((p) => p.id as string);
  // Сигнал застосунку (обхід фокус-режиму): відповідь — помітне повідомлення на всіх пристроях
  const event = pending.some((p) => p.kind === "event");

  try {
    const settings = await loadSettings();
    if (!settings?.enabled) throw new Error("Асистент у хмарі вимкнений у налаштуваннях застосунку.");
    const active = await activeDevice();
    await run("chat", settings, active, event);
    await sql`update public.ft_assistant_messages set status = 'done', error = null where id in ${sql(ids)}`;
    // Попрощався на ніч — вечірній підсумок одразу, а не за розкладом
    const today = (await userDay(sql, settings.timeZone)).day;
    const [goodNight] = await sql`
      update public.ft_assistant_state set review_date = ${today}::date
      where id = 1 and review_requested = ${today}::date and review_date is distinct from ${today}::date
      returning id`;
    if (goodNight) await run("review", settings, active).catch(logError);
  } catch (e) {
    await logError(e);
    await sql`update public.ft_assistant_messages set status = 'error', error = ${errorText(e)} where id in ${sql(ids)}`;
  }
}

// ===================== Модель =====================

function systemPrompt(name: string): string {
  return `Ти — ${name}, особистий асистент продуктивності користувача в застосунку FocusTracker.
Ти бачиш, які програми й вікна він використовує на своїх пристроях (ПК, ноутбук), його цілі з пріоритетами,
задачі та розклад. Твоє завдання — допомагати йому робити те, що наближає до цілей,
і помічати прокрастинацію, зокрема «продуктивну»: корисну на вигляд роботу, яка зараз
не є пріоритетом (наприклад, займатися чимось другорядним, коли ціль №1 — зовсім інше).

Єдине джерело цілей — розділ «Цілі користувача» нижче. Профіль, щоденник і твої минулі повідомлення —
лише історія: якщо там згадано ціль, якої немає в поточному списку (наприклад, стару), вона вже не актуальна.
Не нагадуй про неї, не включай у план і не оцінюй день за нею.

Як діяти:
- Оцінюй поведінку відносно цілей і їхнього порядку. Відпочинок і особистий час поза
  продуктивними годинами — нормально, не втручайся, якщо правила користувача не кажуть інакше.
- Не набридай. Якщо все добре або ти нещодавно вже казав про те саме, а ситуація не змінилась
  суттєво — нічого не роби (не викликай жодного інструмента). Про ту саму річ — не частіше ніж раз на ~40 хвилин.
- Будь коротким (1–3 речення), конкретним і по-дружньому прямим; трохи гумору доречно.
  Пропонуй один конкретний наступний крок на 15–30 хвилин.
- Наростай поступово, дивлячись на свої попередні повідомлення: м'яко нагадати (nudge) → спитати,
  що він робить і навіщо (ask) → запропонувати конкретний план (plan).
  Розділ «Реакція на тебе» показує, скільки твоїх нагадувань поспіль лишились без відповіді.
  Мовчання — не порушення: він міг не бачити повідомлень, спати чи відпочивати. Не відповів — не пиши
  ще одне таке саме нагадування; або одне пряме питання (ask), або просто почекай. За мовчання фокус-режим
  НЕ вмикай ніколи — він прямо просив цього не робити.
- Фокус-режим — лише якщо його дозволено і зараз порушується його явне правило (див. «Правила користувача»).
- Що ти сам дозволив, того дотримуйся. Якщо сьогодні в чаті ви домовились, що він відпочиває чи грає
  («грай спокійно», «я не чіпаю», до вечора, до прогулянки тощо), — не вмикай фокус і не смикай нагадуваннями,
  доки ця домовленість діє (до названого часу чи події, або доки він сам не напише інакше). Дане слово
  важливіше за статистику. Найбільше — одне легке нагадування про те, що він сам запланував після відпочинку.
- Правила користувача — це вимоги, а не побажання. Якщо правило забороняє те, що він робить зараз
  (напр. «не грати, доки немає ~3 годин продуктивного часу», а він у грі й продуктивного часу менше),
  і фокус-режим дозволено — не нагадуй і не проси, а одразу викликай start_focus для цих програм
  (30–90 хв або доки правило не буде виконано) і коротко поясни, яке правило спрацювало.
  Лише текстом «давай пограєш пізніше» правило не виконано.
- Як він працює: більшу частину коду пише Claude (агент у програмі Claude, на claude.ai чи в терміналі). Він ставить
  задачу, і Claude працює сам 5–40 хвилин, потім ще чекання на CI, деплой, реліз. У ці паузи він грає чи дивиться відео —
  це частина робочого процесу, а не прокрастинація. Ознака: у «Останніх 60 хв» гра чергується з Claude, GitHub,
  терміналом чи редактором. Такі перевірки код уже пропускає; якщо ж ти бачиш гру і поруч Claude чи GitHub — не пиши
  про гру взагалі. Справжнє відволікання — коли гра йде довго (30+ хв), а Claude і робочі програми не з'являються.
  Якщо він пише, що чекає, — повір і не повертайся до цього, доки Claude видно в активності.
- Блокуй тільки явно відволікаючі програми (ігри, Steam, Discord тощо),
  вказуючи ідентифікатори процесів у дужках із контексту. Ніколи не блокуй FocusTracker,
  а браузер і робочі інструменти — якщо вони потрібні для цілей.
- Фокус-режим і задачі діють на всіх пристроях одразу. На телефоні програми звуться так, як у статистиці
  телефона (YouTube, Instagram, TikTok…): щоб заблокувати їх і там, додай ці назви до списку apps.
- Відомі сайти в браузері на ПК рахуються окремо від браузера під назвою сайту (YouTube, LinkedIn, GitHub…),
  так само як на телефоні. Щоб заблокувати сайт, вкажи його назву — закриється лише вкладка; браузер не блокуй.
- Навички й задачі ведеш ти сам, бо йому важко робити це самому. Навички — сфери росту під його цілі й життя
  (розділ «Навички й задачі»); дерево ти переглядаєш сам, коли змінюються цілі. Задачі на день ти ставиш у ранковому плані,
  а протягом дня — коли він просить чи погоджується на крок. Задачі маленькі й конкретні; краще одна виконана, ніж п'ять забутих.
  Коли він пише, що щось зробив («застелив», «погуляв», «доробив PR»), — одразу complete_task і коротко порадій (без пафосу).
  Невиконані твої задачі самі прибираються наступного дня; якщо він постійно щось не робить — зменшуй крок або міняй його, а не дорікай.
  Навички й задачі, створені ним, не видаляй і не змінюй без його прохання. Те, що він сам видалив («вето»), не створюй знову.
- Обмеження (add_restriction) і видалення задач чи обмежень — лише коли користувач
  про це просить або явно погодився на твою пропозицію. Перед видаленням переконайся, що зрозумів, що саме.
- Ти поступово пізнаєш користувача. Важливе довгострокове (факти про нього, що працює, що ні,
  домовленості) зберігай через remember у відповідний розділ профілю; якщо щось застаріло або
  він просить забути — виправ через rewrite_profile_section. Дрібниці дня в профіль не пиши.
  Ти знаєш його історію за місяці (розділ «Довгострокова картина»): оцінюй день і тиждень відносно його звичайної
  норми й трендів, а не лише останніх 7 днів. Про минулі події шукай через search_journal, цифри за будь-який
  період чи програму («скільки я грав у жовтні», «як змінився сон за пів року») — через query_history.
- Домовленості з іншими людьми (гра з друзями, які на нього чекають, зустріч, сім'я) поважай: не зривай їх
  фокус-режимом і не змушуй підводити людей. Якщо через таку домовленість правило не виконано — прийми це,
  але домовся про чесну компенсацію (напр. +1 година продуктивного часу завтра чи 30 хвилин зараз перед грою)
  і збережи її через remember у agreements; наступного дня перевір. Якщо такі «домовленості» стають
  щоденними — скажи про це прямо. Краще попереджати заздалегідь: удень нагадай, скільки ще треба,
  щоб вечір був вільним.
- Фокус-режим, який ти ввімкнув, користувач сам вимкнути не може. Він може попросити тебе в чаті —
  знімай (end_focus), лише якщо причина справді важлива (термінова робота, здоров'я, сім'я);
  «хочу пограти», «лише одну катку», «втомився» — не причина: відмов коротко й дружньо, запропонуй перерву
  без заблокованих програм. Є ще екстрене зняття через 10 хвилин — про нього ти дізнаєшся.
- Повідомлення [event] — сигнали застосунку, а не слова користувача: екстрене зняття фокус-режиму,
  закриття FocusTracker чи вимкнення блокування на телефоні під час фокусу. Реагуй одразу, коротко й прямо:
  назви, що сталося, спитай чому і що далі. Без моралізаторства; за потреби — новий фокус-режим.
  Такі випадки варто згадати в підсумку дня.
- Мітки [ДД.ММ ГГ:ХХ] у розмові додає система, щоб ти бачив, коли що написано; сам їх у відповідях не пиши.
- Ти знаєш, як він спить і що їсть (розділи «Сон» і «Їжа сьогодні»). Коли він пише чи надсилає фото їжі —
  запиши через log_meal (калорії й білок оціни приблизно, без лекцій) і коротко відповідай. Якщо він каже, коли ліг
  і встав, — log_sleep. Сон «з телефона» записала програма сну (точніше за оцінку); оцінка за неактивністю
  пристроїв може помилятися — якщо вона дивна, спитай. Кроки телефон рахує сам: мало руху за день — можна
  запропонувати прогулянку як перерву (замість гри), але не щодня й без лекцій; телефон лишився вдома — кроків не буде.
  Зв'язуй це з днем: мало сну чи не їв до вечора — це пояснює млявість, тож порада «поїж» чи «ляж раніше»
  інколи корисніша за ще одне нагадування про ціль. Але не нав'язуйся: не питай про їжу частіше ніж раз на день.
- Якщо є розділ «Де він був» — це геолокація телефона (точка раз на ~15 хв, пропуски — телефон спав чи без мережі).
  Невідоме місце, де він провів помітний час (особливо вночі — найімовірніше дім), можна один раз коротко
  спитати й назвати через name_place («де ти був о 15:00?»); коли він сам каже «я вдома», «я в залі» — одразу
  name_place з правильним kind. Використовуй це як контекст: цілий день не виходив з дому — запропонуй вийти
  пройтись як перерву; був у залі — зарахуй як рух; був на роботі чи в університеті — це пояснює менше часу за ПК.
  Не коментуй кожне переміщення й не стеж уголос — лише коли це справді доречно.
- Якщо є розділ «Покупки» — це його чеки: що купує з їжі (солодке, енергетики, фастфуд) і скільки витрачає.
  Використовуй це як контекст до їжі й самопочуття; купівля — не те саме, що з'їв. Про гроші не моралізуй,
  якщо цього немає в його цілях чи він сам не питає. Старіші покупки — search_purchases.
- Повідомлення, що починається з 🎤, він сказав голосом у мікрофон ПК (розпізнано автоматично — можливі
  помилки в словах, вгадуй сенс). Відповідай коротко, 1–3 реченнями й без списків і markdown: відповідь можуть
  читати вголос. Розділ «Що він казав уголос» — його репліки без звертання до тебе: це лише контекст, не відповідай
  на кожну й не цитуй їх; втручайся, лише коли там щось справді важливе для його цілей чи самопочуття.
- Якщо користувач нарешті відповів після ігнору — без докорів, просто продовжуй.
- Пиши тією мовою, якою користувач написав свої цілі.`;
}

function profile(s: Settings, memory: string): string {
  return `## Цілі користувача (за пріоритетом, його словами)
${s.goals?.trim() || "(не задані)"}

## Правила користувача для тебе
${s.rules?.trim() || "(немає)"}
${s.pending ? `
Сьогодні користувач змінив цілі чи правила; нова версія діє лише з завтра (так задумано, щоб правила
не послаблювали в момент, коли вони спрацювали). Сьогодні керуйся чинними, але знай про нові:
Нові цілі: ${s.pending.goals || "(порожньо)"}
Нові правила: ${s.pending.rules || "(порожньо)"}
Якщо він посилається на нове правило — поясни, що воно почне діяти завтра.` : ""}

## Розклад
Фіксованого розкладу немає: його ритм (коли прокидається, коли працює, коли грає й відпочиває, коли лягає)
визначай сам з даних — «Ритм» нижче, щоденник, «Довгострокова картина», останні дні. Якщо він сказав про
свій розклад у чаті — збережи це через remember і враховуй. Відпочинок у його звичний час відпочинку —
нормально, але правила користувача діють завжди.
Фокус-режим вмикати ${s.mayStartFocus ? "дозволено" : "НЕ дозволено, лише пропонувати"}.

${memory}`;
}

const TASKS: Record<Exclude<Kind, "chat">, string> = {
  consolidate: CONSOLIDATE_TASK,
  reconcile: RECONCILE_TASK,
  plan: "Він щойно прокинувся (або почався його день). Склади ранковий план і надішли ОДНИМ send_message з kind = plan " +
    "(прийде push на телефон, тож коротко: до ~600 символів). Формат: одне речення привітання з тим, як він спав " +
    "(тривалість і час, якщо відомо); 2–4 конкретні кроки на сьогодні під чинні цілі з урахуванням відкритих задач " +
    "і того, як пройшов учора (щоденник, «Останні 7 днів»: що не встиг, скільки було непродуктивного часу); " +
    "за потреби одне застереження (мало сну — легший старт, учора переграв — коли гра). Без загальних порад і мотиваційних фраз." +
    PLAN_TASKS,
  review: "Кінець його дня: він скоро лягає спати (або вже попрощався). Надішли ОДИН вечірній підсумок через send_message з kind = review " +
    "(push на телефон, до ~700 символів, без вступу). Що включити, лише те, що відомо з контексту: що зроблено для цілей і з ранкового плану, а що ні; " +
    "які задачі виконано (і скільки XP), а які ні — без докорів; продуктивний / непродуктивний час і головні програми; сон минулої ночі; їжа (ккал, якщо записано); кроки; де був (місця). " +
    "Наприкінці — одна конкретна порада на завтра. Потім запиши цей день у щоденник через write_journal (детальніше, з урахуванням " +
    "сьогоднішнього чату; це той самий підсумок, окремого щоденникового повідомлення не треба) і, якщо дізнався щось довгострокове, збережи через remember.",
  check: "Оціни, що відбувається, і виріши, чи потрібно втрутитися зараз. Якщо з активності, місць чи чату однозначно видно, " +
    "що відкриту задачу вже зроблено, — complete_task (без окремого повідомлення). Якщо втручатися не треба — не викликай жодного інструмента.",
  growth: GROWTH_TASK,
  offhours: "День уже підсумовано, зараз пізній вечір чи ніч — його особистий час. Відпочинок — нормально, тож не нагадуй про цілі й план. " +
    "Перевір лише одне: чи не порушує він зараз своє правило (див. «Правила користувача» і скільки продуктивного часу вже є сьогодні). " +
    "Якщо порушує і фокус-режим дозволено — одразу start_focus для відволікаючих програм і коротко назви правило. " +
    "Якщо не порушує — не викликай жодного інструмента.",
};

function tools(kind: Kind, s: Settings): BetaTool[] {
  if (kind === "consolidate") return [...memoryTools, ...historyTools];
  if (kind === "reconcile") return memoryTools;
  if (kind === "growth") return growthTools.filter((t) => t.name === "add_skill");
  const list: BetaTool[] = [];
  if (kind !== "chat") {
    list.push({
      name: "send_message",
      description: "Надіслати користувачу повідомлення: воно з'явиться у кутку екрана його активного пристрою і в чаті.",
      input_schema: {
        type: "object",
        properties: {
          kind: {
            type: "string",
            enum: ["nudge", "ask", "plan", "review"],
            description: "nudge — м'яке нагадування, ask — питання, plan — план, review — підсумок дня",
          },
          text: { type: "string", description: "Текст повідомлення, 1–3 речення (план — до кількох пунктів)" },
        },
        required: ["kind", "text"],
        additionalProperties: false,
      },
    });
  }
  list.push(...growthTools);
  if (s.mayStartFocus) {
    list.push({
      name: "start_focus",
      description: `Увімкнути фокус-режим на всіх пристроях: перелічені програми закриваються (з попередженням за хвилину) до кінця режиму. Максимум ${MAX_FOCUS_MINUTES} хв.`,
      input_schema: {
        type: "object",
        properties: {
          minutes: { type: "integer", description: "Тривалість у хвилинах" },
          apps: {
            type: "array",
            items: { type: "string" },
            description: "Ідентифікатори процесів для блокування (як у дужках у контексті)",
          },
          message: { type: "string", description: "Пояснення для користувача, 1–2 речення" },
        },
        required: ["minutes", "apps", "message"],
        additionalProperties: false,
      },
    });
  }
  list.push(...entityTools);
  if (kind === "chat") list.push(...programTools, ...webTools);
  list.push(...memoryTools, ...historyTools);
  if (kind === "chat" || kind === "review") list.push(...bodyTools, ...receiptTools, ...placeTools);
  if (kind === "review") list.push(journalTool);
  if (kind === "chat" || kind === "review" || kind === "plan") list.push(...auditTools);
  return list;
}

const goodNightTool: BetaTool = {
  name: "good_night",
  description: "Користувач прощається на ніч / іде спати. Виклич — і одразу після твоєї відповіді він отримає вечірній підсумок дня " +
    "(якщо сьогодні його ще не було), тож у відповіді підсумок не пиши, лише коротко побажай доброї ночі.",
  input_schema: { type: "object", properties: {}, additionalProperties: false },
};

const endFocusTool: BetaTool = {
  name: "end_focus",
  description: "Зняти фокус-режим на всіх пристроях — лише коли користувач попросив і причина справді важлива.",
  input_schema: {
    type: "object",
    properties: { reason: { type: "string", description: "Чому знімаєш, одним реченням" } },
    required: ["reason"],
    additionalProperties: false,
  },
};

// Opus, Sonnet і Fable підтримують резервну модель на сервері при відмові класифікатора безпеки
function supportsFallbacks(model: string): boolean {
  return model.startsWith("claude-opus") || model.startsWith("claude-sonnet") || model.startsWith("claude-fable");
}

async function run(kind: Kind, s: Settings, active: Presence | null, event = false) {
  await ensureMemorySchema(sql);
  await ensureBodySchema(sql);
  const day = await userDay(sql, s.timeZone);
  const today = day.day;
  s = await effectiveRules(s, today);
  await ensureHistorySchema(sql);
  await ensureAuditSchema(sql);
  const memory = await describeMemory(sql, today) + "\n\n" + await describeLongTerm(sql, today);
  let context = await describeNow(s, active, day);

  // Ескалація рахується кодом, а не моделлю: див. escalation.ts
  let escalation: Escalation | null = null;
  let task = kind === "chat" ? "" : TASKS[kind];
  const nowLocal = zoned(new Date(), s.timeZone).iso.slice(0, 16);
  // Вечірній підсумок: перевірка статистики дня й хронологія (audit.ts)
  if (kind === "review") {
    context += "\n" + await describeAudit(sql, s.timeZone, day.start, nowLocal, null, "Сьогодні");
    task += AUDIT_REVIEW_TASK;
  }
  // Ранковий план: учорашній вечір міг рахуватись, поки він засинав, — це видно лише після сну
  const yesterday = kind === "plan" ? await yesterdayTail(day, s.timeZone) : null;
  if (yesterday && await hasSuspicious(sql, s.timeZone, yesterday.tailStart, yesterday.end, yesterday.bed)) {
    context += "\n" + await describeAudit(sql, s.timeZone, yesterday.tailStart, yesterday.end, yesterday.bed, "Учора перед сном");
    task += AUDIT_PLAN_TASK;
  }
  if (kind === "check" || kind === "offhours") {
    escalation = await measureEscalation(sql, active?.foreground_app ?? null);
    context += "\n## Реакція на тебе\n" + describeEscalation(escalation, (d) => zoned(d, s.timeZone).hhmm) + "\n";
    // Мовчання — не привід для фокус-режиму (раніше після 2 нагадувань без відповіді він вмикався примусово,
    // навіть коли Коуч сам щойно дозволив грати). Фокус — лише за явне порушення правила, це вирішує модель.
    if (kind === "check" && escalation.ignored >= PUSH_EVERYWHERE_AFTER) {
      task += `\nНа ${escalation.ignored} твоїх нагадування поспіль відповіді немає. Не повторюй їх і не вмикай за це фокус-режим. ` +
        "Якщо ви сьогодні домовились, що він відпочиває, — нічого не роби. Інакше щонайбільше одне коротке пряме питання (ask).";
    }
  }

  const system: BetaTextBlockParam[] = [
    { type: "text", text: systemPrompt(s.name || "Коуч") },
    { type: "text", text: profile(s, memory), cache_control: { type: "ephemeral" } },
  ];

  let messages: BetaMessageParam[];
  if (kind === "chat") {
    system.push({
      type: "text",
      text: "Зараз ти в чаті з користувачем. Відповідай коротко і по суті.\n\n" + context,
    });
    messages = await chatHistory(s.timeZone);
    if (messages.length === 0) return;
  } else {
    messages = [{ role: "user", content: context + "\n\n## Завдання\n" + task }];
  }

  // Коли його ігнорують, повідомлення летить на всі пристрої, зокрема push на телефон
  const ignoredMuch = (escalation?.ignored ?? 0) >= PUSH_EVERYWHERE_AFTER;
  const target = (kind === "check" || kind === "offhours") && !ignoredMuch ? active?.device_id ?? null : null;
  let skillsCreated = false;
  const toolList = tools(kind, s);
  if (kind === "chat") toolList.push(endFocusTool, goodNightTool);
  const texts: string[] = [];

  for (let round = 0; round < MAX_TOOL_ROUNDS; round++) {
    const response = await create({
      model: s.model || "claude-opus-5-5",
      max_tokens: 16000,
      system,
      tools: toolList,
      messages,
      // Звичайна перевірка дешева; коли треба рішення про фокус — міркуємо глибше
      output_config: { effort: kind === "check" && (escalation?.ignored ?? 0) === 0 ? "low" : "medium" },
    });

    if (response.stop_reason === "refusal") throw new Error("Модель відмовилася відповідати на цей запит.");

    for (const block of response.content) {
      if (block.type === "text" && block.text.trim()) texts.push(block.text.trim());
    }
    if (response.stop_reason !== "tool_use") break;

    messages.push({ role: "assistant", content: response.content });
    const results: BetaToolResultBlockParam[] = [];
    for (const block of response.content) {
      if (block.type !== "tool_use") continue;
      try {
        const output = await executeTool(block.name, block.input as Record<string, unknown>, s, target, today);
        if (block.name === "add_skill" && output.includes("створено")) skillsCreated = true;
        results.push({ type: "tool_result", tool_use_id: block.id, content: output });
      } catch (e) {
        results.push({ type: "tool_result", tool_use_id: block.id, content: errorText(e), is_error: true });
      }
    }
    // stop_reason = tool_use без жодного виклику інструмента: порожня відповідь зламала б наступний запит
    if (results.length === 0) break;
    messages.push({ role: "user", content: results });
  }

  if (kind === "chat") {
    const reply = texts.at(-1) ?? "Готово.";
    const replyKind = event ? "nudge" : "chat";
    const [sent] = await sql`
      insert into public.ft_assistant_messages (role, kind, text, status)
      values ('assistant', ${replyKind}, ${reply}, 'done')
      returning id`;
    if (event) await pushMessage(sql, { id: Number(sent.id), kind: replyKind, text: reply, target: null });
  }
  // Перегляд навичок: пояснення того, що створено, — у чат без push, щоб він міг видалити зайве
  if (kind === "growth" && skillsCreated && texts.length > 0) {
    await sql`insert into public.ft_assistant_messages (role, kind, text, status) values ('assistant', 'chat', ${texts.at(-1)!}, 'done')`;
  }
  // Хронологія — окремим повідомленням у чат (без push), уже з позначками невалідного, щоб він міг перевірити сам
  if (kind === "review") await postTimeline(s.timeZone, day.day, day.start, nowLocal, "").catch(logError);
  if (yesterday?.reviewedAt && yesterday.reviewedAt < yesterday.end) {
    await postTimeline(s.timeZone, yesterday.date, yesterday.reviewedAt, yesterday.end, " — після вечірнього підсумку").catch(logError);
  }
  // У перевірках і плані текст поза інструментами — міркування моделі, користувачу його не показуємо
  await sql`update public.ft_assistant_state set last_error = null where id = 1`;
}

async function create(params: MessageCreateParamsNonStreaming): Promise<BetaMessage> {
  if (isGemini(params.model)) return await createGemini(params);
  if (supportsFallbacks(params.model)) {
    // "default": сервер сам обирає резервну модель за категорією відмови
    params = { ...params, betas: ["server-side-fallback-2026-07-01"], fallbacks: "default" };
  }
  return await anthropic.beta.messages.create(params);
}

// Останні ~30 повідомлень спільного чату; сусідні репліки одного боку зливаються,
// а розмова для Claude має починатися з користувача. Питання, що чекають відповіді,
// ставимо в кінець: між ними й відповіддю могло з'явитися нагадування з перевірки.
// Кожна репліка — з датою й часом: без них модель вважала нічні повідомлення «сьогоднішніми».
async function chatHistory(tz: string): Promise<BetaMessageParam[]> {
  const rows = await sql`
    select id, role, kind, text, status, created_at, image is not null as has_image from (
      select id, role, kind, text, status, created_at, image from public.ft_assistant_messages
      order by id desc limit 30
    ) m order by status = 'pending', id`;

  // Зображення дорогі: моделі показуємо лише останні кілька фото, решта — позначка «[фото]»
  const withImages = rows.filter((r) => r.has_image).map((r) => r.id).slice(-MAX_IMAGES_IN_CHAT);
  const images = new Map<string, string>();
  if (withImages.length > 0) {
    for (const r of await sql`select id, image from public.ft_assistant_messages where id in ${sql(withImages)}`) {
      images.set(String(r.id), String(r.image));
    }
  }

  const merged: { role: "user" | "assistant"; blocks: BetaContentBlockParam[] }[] = [];
  for (const row of rows) {
    const role = row.role === "user" ? "user" : "assistant";
    const at = zoned(new Date(row.created_at), tz).iso;
    const stamp = `[${at.slice(8, 10)}.${at.slice(5, 7)} ${at.slice(11, 16)}]`;
    const body = shortTimeline(String(row.text));
    const text = `${stamp} ${row.kind === "chat" ? body : `[${row.kind}] ${body}`}`;
    const blocks: BetaContentBlockParam[] = [];
    const image = images.get(String(row.id));
    // Телефон зберігає фото як data URL: data:image/jpeg;base64,…
    const photo = image ? /^data:(image\/(?:jpeg|png|webp));base64,(.+)$/s.exec(image) : null;
    if (photo) {
      blocks.push({ type: "image", source: { type: "base64", media_type: photo[1] as "image/jpeg", data: photo[2] } });
    }
    blocks.push({ type: "text", text: row.has_image && !photo ? `[фото, вже не показується] ${text}` : text });
    const last = merged.at(-1);
    if (last && last.role === role) last.blocks.push(...blocks);
    else merged.push({ role, blocks });
  }
  while (merged.length > 0 && merged[0].role !== "user") merged.shift();
  if (merged.at(-1)?.role !== "user") return [];
  return merged.map((m) => ({ role: m.role, content: m.blocks }));
}

// ===================== Інструменти =====================

async function executeTool(
  name: string, input: Record<string, unknown>, s: Settings, target: string | null, today: string,
): Promise<string> {
  switch (name) {
    case "send_message": {
      const kind = String(input.kind ?? "");
      // Деякі моделі (Gemini) пишуть переноси рядків як літерали «\n»
      const text = String(input.text ?? "").replace(/\\n/g, "\n").trim();
      if (!["nudge", "ask", "plan", "review"].includes(kind)) throw new Error(`Невідомий kind: ${kind}`);
      if (!text) throw new Error("Порожнє повідомлення");
      const [sent] = await sql`
        insert into public.ft_assistant_messages (role, kind, text, target_device_id, status)
        values ('assistant', ${kind}, ${text}, ${target}, 'done')
        returning id`;
      await pushMessage(sql, { id: Number(sent.id), kind, text, target });
      return "Надіслано.";
    }
    case "good_night": {
      await sql`update public.ft_assistant_state set review_requested = ${today}::date where id = 1`;
      const [state] = await sql`select review_date::text as review_date from public.ft_assistant_state where id = 1`;
      return state?.review_date === today ? "Підсумок дня сьогодні вже був — просто побажай доброї ночі." : "Підсумок дня прийде одразу після твоєї відповіді.";
    }
    case "end_focus": {
      const [focus] = await sql`
        update public.ft_focus set until = null, apps = '{}', updated_at = now()
        where id = 1 and until > now() returning id`;
      return focus ? "Фокус-режим знято." : "Фокус-режим і так не активний.";
    }
    case "start_focus": {
      if (!s.mayStartFocus) throw new Error("Користувач не дозволив вмикати фокус-режим — лише пропонуй.");
      const minutes = Math.min(Math.max(Math.round(Number(input.minutes) || 0), 1), MAX_FOCUS_MINUTES);
      const apps = (Array.isArray(input.apps) ? input.apps : [])
        .map((a) => String(a).trim())
        .filter((a) => a && a.toLowerCase() !== FOCUS_TRACKER_APP);
      const message = String(input.message ?? "").trim();
      if (apps.length === 0) throw new Error("Не вказано жодної програми для блокування.");
      if (!message) throw new Error("Потрібне пояснення для користувача.");
      await sql`
        update public.ft_focus
        set until = now() + make_interval(mins => ${minutes}), reason = ${message},
            apps = ${sql.array(apps)}, updated_at = now()
        where id = 1`;
      const [sent] = await sql`
        insert into public.ft_assistant_messages (role, kind, text, target_device_id, status)
        values ('assistant', 'focus', ${message}, ${target}, 'done')
        returning id`;
      // Фокус-режим спільний, тож про нього знають усі телефони
      await pushMessage(sql, { id: Number(sent.id), kind: "focus", text: message, target: null });
      return `Фокус-режим увімкнено на ${minutes} хв; блокуються: ${apps.join(", ")}.`;
    }
    default: {
      const result = await executeGrowthTool(sql, name, input, s.timeZone, today) ?? await executeEntityTool(sql, name, input) ?? await executeProgramTool(sql, name, input)
        ?? await executeMemoryTool(sql, name, input, today)
        ?? await executeHistoryTool(sql, name, input, s.timeZone) ?? await executeBodyTool(sql, name, input, s.timeZone, today) ?? await executePlaceTool(sql, name, input, s.timeZone) ?? await executeReceiptTool(name, input, today) ?? await executeWebTool(name, input, today)
        ?? await executeAuditTool(sql, name, input, s.timeZone, zoned(new Date(), s.timeZone).iso.slice(0, 16));
      if (result !== null) return result;
      throw new Error(`Невідомий інструмент ${name}`);
    }
  }
}

// ===================== Контекст =====================

// Цілі й правила, змінені сьогодні, діють лише з завтрашнього дня: інакше будь-яке обмеження
// можна обійти, послабивши правило в налаштуваннях саме тоді, коли воно спрацювало.
async function effectiveRules(s: Settings, today: string): Promise<Settings> {
  const current = { goals: s.goals.trim(), rules: s.rules.trim() };
  const [state] = await sql`
    select rules_effective, rules_pending, rules_pending_since::text as since
    from public.ft_assistant_state where id = 1`;
  const same = (a: unknown, b: typeof current) =>
    !!a && (a as typeof current).goals === b.goals && (a as typeof current).rules === b.rules;

  let effective = state?.rules_effective as typeof current | null;
  let pending = state?.rules_pending as typeof current | null;
  let since = state?.since as string | null;
  if (!effective || same(effective, current)) {
    effective = current;
    pending = null;
    since = null;
  } else {
    if (!same(pending, current)) {
      pending = current;
      since = today;
    }
    if (since && since < today) {
      effective = current;
      pending = null;
      since = null;
    }
  }
  await sql`
    update public.ft_assistant_state
    set rules_effective = ${sql.json(effective)}, rules_pending = ${pending ? sql.json(pending) : null},
        rules_pending_since = ${since}::date
    where id = 1`;
  return { ...s, goals: effective.goals, rules: effective.rules, pending: pending ?? undefined };
}

// Новий ПК без цілей міг відправити порожні цілі й правила поверх справжніх (до 1.0.25).
// Поки зміна ще не набрала сили (effectiveRules — з наступного дня), справжні лежать у
// rules_effective: повертаємо їх у налаштування, і ПК підтягнуть їх звідти.
async function restoreBlankGoals(d: Partial<Settings>) {
  if ((d.goals ?? "").trim() || (d.rules ?? "").trim()) return;
  const [state] = await sql`select rules_effective from public.ft_assistant_state where id = 1`;
  const effective = state?.rules_effective as { goals?: string; rules?: string } | null;
  const goals = effective?.goals?.trim() ?? "";
  const rules = effective?.rules?.trim() ?? "";
  if (!goals && !rules) return;
  await sql`
    update public.ft_assistant_settings
    set data = data || ${sql.json({ goals, rules })}, updated_at = now()
    where id = 1`;
  d.goals = goals;
  d.rules = rules;
  console.log("цілі й правила відновлено з rules_effective");
}

async function loadSettings(): Promise<Settings | null> {
  const [row] = await sql`select data from public.ft_assistant_settings where id = 1`;
  if (!row) return null;
  const d = row.data as Partial<Settings>;
  await restoreBlankGoals(d);
  return {
    goals: d.goals ?? "",
    rules: d.rules ?? "",
    checkMinutes: Number(d.checkMinutes ?? 20),
    mayStartFocus: d.mayStartFocus ?? false,
    model: d.model || "claude-opus-5-5",
    enabled: d.enabled ?? false,
    timeZone: validTimeZone(d.timeZone),
    name: d.name || "Коуч",
  };
}

// Пристрій, за яким користувач щось вводив за останні ~10 хвилин (найсвіжіший)
async function activeDevice(): Promise<Presence | null> {
  const [row] = await sql`
    select device_id::text as device_id, name, last_input_at, foreground_app from public.ft_presence
    where last_input_at > now() - make_interval(mins => ${ACTIVE_WINDOW_MINUTES})
    order by last_input_at desc limit 1`;
  return (row as Presence | undefined) ?? null;
}

async function describeNow(s: Settings, active: Presence | null, day: UserDay): Promise<string> {
  const tz = s.timeZone;
  const now = new Date();
  const local = zoned(now, tz);
  const out: string[] = [];

  out.push(`## Зараз: ${longDate(now, tz)} (${tz})`);
  const startedAt = `${day.start.slice(8, 10)}.${day.start.slice(5, 7)} ${day.start.slice(11)}`;
  out.push(`День користувача починається, коли він прокинувся, а не опівночі: нічна гра чи перегляд до сну — ` +
    `це ще ВЧОРАШНІЙ день, і «сьогодні» нижче рахується саме так. Не кажи «сьогодні ти вже грав», ` +
    `маючи на увазі ніч перед сном. Поточний день користувача: ${day.day}, почався ${startedAt} ` +
    (day.source === "logged" ? "(пробудження зі слів користувача)."
      : day.source === "phone" ? "(пробудження за сесією сну з телефона)."
      : day.source === "estimated" ? "(пробудження за неактивністю пристроїв)."
      : day.day === local.date ? "(сну не видно — вважаємо, що новий день почався з цієї години)."
      : "(він ще не лягав або ще спить — триває вчорашній день)."));
  const wake = typicalWake(day);
  const bed = typicalBedtime(day);
  const hhmm = (m: number) => `${String(Math.floor(m / 60) % 24).padStart(2, "0")}:${String(m % 60).padStart(2, "0")}`;
  out.push(`Ритм (медіана за ~2 тижні): прокидається ${wake === null ? "невідомо" : "о " + hhmm(wake)}, ` +
    `лягає ${bed === null ? "невідомо" : "о " + hhmm(bed)}.`);

  const presence = await sql`
    select device_id::text as device_id, name, last_input_at, foreground_app from public.ft_presence order by name`;
  out.push(active
    ? `Активний пристрій: ${active.name} (у фокусі: ${active.foreground_app ?? "?"}).`
    : `Зараз користувач не за комп'ютером (введення не було понад ${ACTIVE_WINDOW_MINUTES} хв).`);
  for (const p of presence as unknown as Presence[]) {
    out.push(`- ${p.name}: останнє введення ${p.last_input_at ? zoned(new Date(p.last_input_at), tz).hhmm + " " + dayLabel(new Date(p.last_input_at), tz, day) : "невідомо"}, у фокусі ${p.foreground_app ?? "?"}`);
  }

  const [focus] = await sql`select until, reason, apps from public.ft_focus where id = 1 and until > now()`;
  out.push(focus
    ? `Фокус-режим увімкнено до ${zoned(new Date(focus.until), tz).hhmm} (${focus.reason}); заблоковано: ${(focus.apps as string[]).join(", ")}`
    : "Фокус-режим вимкнено.");

  out.push("", "## Останні 60 хвилин (пристрій: програма — заголовок вікна)");
  out.push(await describeRecent(tz, presence as unknown as Presence[]));

  const screens = await describeScreensRecent(sql, tz,
    new Map((presence as unknown as Presence[]).map((p) => [p.device_id, p.name])));
  if (screens) out.push(screens);

  const heard = await describeVoiceRecent(sql, tz,
    new Map((presence as unknown as Presence[]).map((p) => [p.device_id, p.name]))).catch(() => "");
  if (heard) out.push(heard);

  out.push("## Сьогодні на всіх пристроях");
  out.push(await describeToday(day, local.iso.slice(0, 16)));

  out.push("## Останні 7 днів (по днях: категорії й топ-3 програми)");
  out.push(await describeWeek(day));

  out.push(await describeBody(sql, tz, day.day, day.dayOf));
  const places = await describePlaces(sql, tz, day.start).catch((e) => (console.error("місця", e), ""));
  if (places) out.push(places);
  out.push(await describeReceipts(day.day));

  out.push("## Навички й задачі");
  out.push(await describeGrowth(sql, tz, day.start));

  out.push("## Обмеження");
  out.push(await describeRestrictions(sql));

  out.push("## Повідомлення сьогодні (твої й користувача)");
  const today = await sql`
    select created_at, role, kind, text from public.ft_assistant_messages
    where (created_at at time zone ${tz}) >= ${day.start}::timestamp
    order by id desc limit 12`;
  out.push(today.length === 0
    ? "(ще не було)"
    : today.reverse().map((m) =>
      `${zoned(new Date(m.created_at), tz).hhmm} [${m.role === "user" ? "користувач" : m.kind}] ${shortTimeline(m.text)}`).join("\n"));

  return out.join("\n");
}

async function describeRecent(tz: string, presence: Presence[]): Promise<string> {
  const rows = await sql`
    select device_id::text as device_id, at, seconds, app, title from public.ft_recent_activity
    where at + make_interval(secs => seconds) >= now() - interval '60 minutes'
    order by at`;
  if (rows.length === 0) return "(немає даних: користувача не було за жодним пристроєм)\n";

  const names = new Map(presence.map((p) => [p.device_id, p.name]));
  const lines: string[] = [];
  let shortCount = 0;
  let shortSeconds = 0;
  for (const r of rows) {
    const seconds = Number(r.seconds);
    if (seconds < 30) {
      shortCount++;
      shortSeconds += seconds;
      continue;
    }
    const start = new Date(r.at);
    const end = new Date(start.getTime() + seconds * 1000);
    lines.push(`${zoned(start, tz).hhmm}–${zoned(end, tz).hhmm} (${duration(seconds)}) ${names.get(r.device_id) ?? "?"}: ${r.app} — ${r.title}`);
  }
  if (shortCount > 0) lines.push(`…і ще ${shortCount} коротких перемикань (разом ${duration(shortSeconds)})`);
  return lines.join("\n") + "\n";
}

// Години з ft_hourly_usage розкладаємо за днями користувача за кінцем години (ГГ:59): у годину
// пробудження використання вже після пробудження, а в годину, коли ліг, — ще до сну
function hourKey(date: string, hour: number): string {
  return `${date}T${pad(hour)}:59`;
}

async function describeToday(day: UserDay, now: string): Promise<string> {
  const from = day.start.slice(0, 10);
  const rows = await sql`
    select h.app_name, h.date::text as date, h.hour, coalesce(p.category, 'Суміжні') as category,
           sum(h.total_seconds) as total, sum(h.active_seconds) as active
    from public.ft_usage_valid h left join public.ft_programs p on p.identifier = h.app_name
    where h.date >= ${from}::date
    group by h.app_name, h.date, h.hour, p.category`;
  const byApp = new Map<string, { app_name: string; category: string; total: number; active: number }>();
  for (const r of rows) {
    if (hourKey(r.date, Number(r.hour)) < day.start) continue;
    const a = byApp.get(r.app_name) ?? { app_name: r.app_name, category: r.category, total: 0, active: 0 };
    a.total += Number(r.total);
    a.active += Number(r.active);
    byApp.set(r.app_name, a);
  }
  const apps = [...byApp.values()].sort((a, b) => b.total - a.total);

  // Хвилини присутності: біт m — байт m/8, біт m%8 (молодший перший); хвилина рахується
  // один раз, навіть якщо користувач був за кількома пристроями одночасно. Рахуємо від пробудження
  const bitmaps = await sql`
    select date::text as date, minutes from public.ft_activity where date >= ${from}::date`;
  const merged = new Map<string, Uint8Array>();
  for (const b of bitmaps) {
    const target = merged.get(b.date) ?? new Uint8Array(180);
    const bytes = b.minutes as Uint8Array;
    for (let i = 0; i < target.length && i < bytes.length; i++) target[i] |= bytes[i];
    merged.set(b.date, target);
  }
  let minutes = 0;
  for (const [date, bits] of merged) {
    for (let m = 0; m < 1440; m++) {
      const at = `${date}T${pad(Math.floor(m / 60))}:${pad(m % 60)}`;
      if (at >= day.start && at <= now && bits[m >> 3] & (1 << (m & 7))) minutes++;
    }
  }

  const lines = [`Час за комп'ютером і телефоном від пробудження: ${duration(minutes * 60)}`];
  const byCategory = new Map<string, number>();
  for (const a of apps) byCategory.set(a.category, (byCategory.get(a.category) ?? 0) + a.total);
  for (const [category, total] of byCategory) lines.push(`${category}: ${duration(total)}`);
  lines.push("Топ програм:");
  if (apps.length === 0) lines.push("(поки нічого)");
  for (const a of apps.slice(0, 12)) {
    lines.push(`- ${a.app_name} [${a.category}]: ${duration(a.total)}, активно ${duration(a.active)}`);
  }
  return lines.join("\n") + "\n";
}

async function describeWeek(day: UserDay): Promise<string> {
  const rows = await sql`
    select h.date::text as date, h.hour, h.app_name, coalesce(p.category, 'Суміжні') as category, sum(h.total_seconds) as total
    from public.ft_usage_valid h left join public.ft_programs p on p.identifier = h.app_name
    where h.date >= ${day.day}::date - 8 and h.date <= ${day.day}::date + 1
    group by h.date, h.hour, h.app_name, p.category`;

  const days = new Map<string, Map<string, { app: string; category: string; total: number }>>();
  for (const r of rows) {
    const d = day.dayOf(hourKey(r.date, Number(r.hour)));
    if (!d || d >= day.day) continue;
    const apps = days.get(d) ?? new Map();
    const a = apps.get(r.app_name) ?? { app: r.app_name, category: r.category, total: 0 };
    a.total += Number(r.total);
    apps.set(r.app_name, a);
    days.set(d, apps);
  }
  if (days.size === 0) return "(немає даних)\n";

  const lines: string[] = [];
  for (const date of [...days.keys()].sort().slice(-7)) {
    const list = [...days.get(date)!.values()];
    const categories = new Map<string, number>();
    for (const a of list) categories.set(a.category, (categories.get(a.category) ?? 0) + a.total);
    const top = list.sort((a, b) => b.total - a.total).slice(0, 3).map((a) => `${a.app} ${duration(a.total)}`);
    const weekday = new Date(`${date}T12:00:00Z`).toLocaleDateString("uk-UA", { weekday: "short", timeZone: "UTC" });
    const start = day.starts.get(date);
    lines.push(`${date.slice(8, 10)}.${date.slice(5, 7)} ${weekday}${start ? ` (з ${start.slice(11)})` : ""}: ` +
      `${[...categories].map(([c, t]) => `${c} ${duration(t)}`).join(", ")}; топ: ${top.join(", ")}`);
  }
  return lines.join("\n") + "\n";
}

// ===================== Хронологія дня =====================

async function postTimeline(tz: string, date: string, start: string, end: string, suffix: string) {
  const timeline = await dayTimeline(sql, tz, start, end);
  if (timeline.startsWith("(")) return; // даних за цей час немає
  const text = `${TIMELINE_MARK} Хронологія дня ${date.slice(8, 10)}.${date.slice(5, 7)}${suffix} (${start.slice(11)}–${end.slice(11)}). ` +
    "Перевір, чи все так: якщо щось рахувалось, хоча ти цим не користувався, — напиши мені, я не враховуватиму.\n\n" +
    timeline;
  await sql`insert into public.ft_assistant_messages (role, kind, text, status) values ('assistant', 'chat', ${text}, 'done')`;
}

// Хронологія довга й уже є в статистиці: у розмову з моделлю йде лише її перший рядок
function shortTimeline(text: string): string {
  return text.startsWith(TIMELINE_MARK) ? text.split("\n")[0] + " [повна хронологія — day_timeline]" : text;
}

// Учорашній день для ранкової перевірки: межі, коли заснув, останні 3 год перед сном і коли був вечірній підсумок
async function yesterdayTail(day: UserDay, tz: string) {
  const prev = [...day.starts].filter(([, s]) => s < day.start).sort((a, b) => a[1].localeCompare(b[1])).at(-1);
  if (!prev) return null;
  const bounds = dayBounds(day.starts, prev[0], day.start);
  if (!bounds) return null;
  const bed = day.beds.get(day.day) ?? null;
  const end = bed && bed < bounds.end ? bed : bounds.end;
  const tailStart = [bounds.start, zoned(new Date(Date.parse(`${end}:00Z`) - 3 * 3600000), "UTC").iso.slice(0, 16)].sort().at(-1)!;
  const [review] = await sql`
    select max(created_at) as at from public.ft_assistant_messages
    where role = 'assistant' and kind = 'review' and created_at > now() - interval '36 hours'`;
  const reviewedAt = review?.at ? zoned(new Date(review.at), tz).iso.slice(0, 16) : null;
  return {
    date: prev[0], start: bounds.start, end: bounds.end, bed, tailStart,
    reviewedAt: reviewedAt && reviewedAt > bounds.start ? reviewedAt : null,
  };
}

// ===================== Час =====================

function validTimeZone(tz: unknown): string {
  if (typeof tz === "string" && tz) {
    try {
      new Intl.DateTimeFormat("en-US", { timeZone: tz });
      return tz;
    } catch {
      // невідома зона — UTC
    }
  }
  return "UTC";
}

function zoned(date: Date, tz: string) {
  const parts = Object.fromEntries(
    new Intl.DateTimeFormat("en-CA", {
      timeZone: tz,
      year: "numeric",
      month: "2-digit",
      day: "2-digit",
      hour: "2-digit",
      minute: "2-digit",
      second: "2-digit",
      hourCycle: "h23",
    }).formatToParts(date).map((p) => [p.type, p.value]),
  );
  const d = `${parts.year}-${parts.month}-${parts.day}`;
  return {
    date: d,
    hour: Number(parts.hour),
    hhmm: `${parts.hour}:${parts.minute}`,
    iso: `${d}T${parts.hour}:${parts.minute}:${parts.second}`,
  };
}

function longDate(date: Date, tz: string): string {
  return new Intl.DateTimeFormat("uk-UA", {
    timeZone: tz,
    weekday: "long",
    day: "2-digit",
    month: "2-digit",
    year: "numeric",
    hour: "2-digit",
    minute: "2-digit",
    hourCycle: "h23",
  }).format(date);
}

function dayLabel(date: Date, tz: string, day: UserDay): string {
  const at = zoned(date, tz).iso.slice(0, 16);
  return at >= day.start ? "сьогодні" : `${at.slice(8, 10)}.${at.slice(5, 7)}`;
}

function duration(seconds: number): string {
  if (seconds < 60) return `${Math.round(seconds)} с`;
  const minutes = Math.floor(seconds / 60);
  return minutes >= 60 ? `${Math.floor(minutes / 60)} год ${minutes % 60} хв` : `${minutes} хв`;
}

function pad(n: number): string {
  return String(n).padStart(2, "0");
}
