// Ескалація, коли Коуча ігнорують. Раніше все вирішувала модель, і на практиці вона роками
// писала м'які нагадування, а до фокус-режиму так і не доходила (особливо Gemini на низьких міркуваннях).
// Тепер рівень ескалації рахується тут, у коді, з фактів: скільки втручань поспіль лишились
// без відповіді і чи користувач досі в непродуктивних програмах.

import type postgres from "npm:postgres@3.4.9";

type Sql = ReturnType<typeof postgres>;

const UNPRODUCTIVE = "Непродуктивні";
const PRODUCTIVE = "Продуктивні";
// Скільки годин назад шукаємо незважені нагадування
const IGNORE_WINDOW_HOURS = 3;
// Після стількох нагадувань без відповіді — push на всі пристрої
export const PUSH_EVERYWHERE_AFTER = 2;
// Після стількох — фокус-режим без питань (якщо його дозволено і користувач досі відволікається)
export const FORCE_FOCUS_AFTER = 2;
export const FORCED_FOCUS_MINUTES = 45;

export interface Escalation {
  // Нагадувань і питань Коуча (nudge/ask; план дня відповіді не вимагає) поспіль без відповіді користувача
  ignored: number;
  lastIgnoredAt: Date | null;
  // Хвилини за останні 60 хв за категоріями програм
  productive60: number;
  unproductive60: number;
  // Непродуктивні хвилини за останні 20 хв
  unproductive20: number;
  // Непродуктивні програми останньої години (ідентифікатори), від найдовшої
  distractingApps: string[];
  foregroundDistracting: boolean;
}

export async function measureEscalation(sql: Sql, foregroundApp: string | null): Promise<Escalation> {
  // Відлік — з останньої репліки користувача або останнього фокус-режиму (після нього рахуємо заново)
  const [row] = await sql`
    with since as (
      select greatest(
        now() - make_interval(hours => ${IGNORE_WINDOW_HOURS}),
        (select max(created_at) from public.ft_assistant_messages where role = 'user'),
        (select max(created_at) from public.ft_assistant_messages where role = 'assistant' and kind = 'focus')
      ) as at
    )
    select count(*)::int as ignored, max(created_at) as last_at
    from public.ft_assistant_messages, since
    where role = 'assistant' and kind in ('nudge', 'ask') and created_at > since.at`;

  // Хвилини кожної програми, обрізані до вікна; категорії — зі спільних налаштувань програм
  const apps = await sql`
    select a.app, coalesce(p.category, '') as category,
      sum(greatest(0, extract(epoch from least(now(), a.at + make_interval(secs => a.seconds))
        - greatest(a.at, now() - interval '60 minutes')))) / 60 as m60,
      sum(greatest(0, extract(epoch from least(now(), a.at + make_interval(secs => a.seconds))
        - greatest(a.at, now() - interval '20 minutes')))) / 60 as m20
    from public.ft_recent_activity a left join public.ft_programs p on lower(p.identifier) = lower(a.app)
    where a.at + make_interval(secs => a.seconds) >= now() - interval '60 minutes'
    group by a.app, p.category`;

  let productive60 = 0, unproductive60 = 0, unproductive20 = 0;
  const distracting: { app: string; minutes: number }[] = [];
  const distractingSet = new Set<string>();
  for (const a of apps) {
    const m60 = Number(a.m60), m20 = Number(a.m20);
    if (a.category === PRODUCTIVE) productive60 += m60;
    if (a.category === UNPRODUCTIVE) {
      unproductive60 += m60;
      unproductive20 += m20;
      distractingSet.add(String(a.app).toLowerCase());
      if (m60 >= 2 && String(a.app).toLowerCase() !== "focustracker.app") distracting.push({ app: a.app, minutes: m60 });
    }
  }
  distracting.sort((x, y) => y.minutes - x.minutes);

  return {
    ignored: Number(row?.ignored ?? 0),
    lastIgnoredAt: row?.last_at ? new Date(row.last_at) : null,
    productive60: Math.round(productive60),
    unproductive60: Math.round(unproductive60),
    unproductive20: Math.round(unproductive20),
    distractingApps: distracting.map((d) => d.app),
    foregroundDistracting: !!foregroundApp && distractingSet.has(foregroundApp.toLowerCase()),
  };
}

// Він справді досі відволікається, а не працює паралельно з грою (чекає Claude чи деплой)
export function stillDistracted(e: Escalation): boolean {
  return e.unproductive20 >= 10 && e.foregroundDistracting && e.productive60 < 15 && e.distractingApps.length > 0;
}

export function describeEscalation(e: Escalation, hhmm: (d: Date) => string): string {
  const lines = [
    `Останні 60 хв: продуктивні програми ${e.productive60} хв, непродуктивні ${e.unproductive60} хв ` +
    `(з них за останні 20 хв — ${e.unproductive20} хв).`,
  ];
  if (e.distractingApps.length > 0) lines.push(`Непродуктивні програми години: ${e.distractingApps.join(", ")}.`);
  lines.push(e.ignored === 0
    ? "Твоїх нагадувань без відповіді немає."
    : `Твоїх нагадувань поспіль без відповіді: ${e.ignored} (останнє о ${hhmm(e.lastIgnoredAt!)}). ` +
      "Відповіді в чаті на них не було.");
  return lines.join("\n");
}

// ===================== «Чекаю на Claude» =====================
// Поки Claude (чи деплой, CI) працює, він грає між запитами — це не прокрастинація. Раніше виняток був
// лише в промпті, і модель на кожній перевірці знову писала «бачу Відьмака», навіть коли він щойно
// пояснив, що чекає. Тепер це вирішує код: перевірку в такому стані просто пропускаємо.

// Робочі інструменти, на які він дивиться, коли чекає: Claude (програма, сайт), GitHub, редактори, термінали
const WORK_APPS = new Set([
  "claude", "claude.ai", "github", "gitlab", "supabase", "githubdesktop",
  "code", "devenv", "rider64", "idea64", "pycharm64", "webstorm64", "cursor", "windsurf", "zed",
  "windowsterminal", "powershell", "pwsh", "cmd", "wsl", "mobaxterm", "putty", "docker desktop",
]);
// Вкладка чи вікно, де видно Claude, навіть якщо сайт не розпізнано (заголовок «… - Claude»)
const WORK_TITLE = /\bclaude\b/i;
// Він сам написав, що чекає: «жду клода», «чекаю на Claude», «waiting for deploy», «жду CI»…
const WAIT_WORDS = /(жду|ждём|ждем|чекаю|чекаємо|ожида|очіку|waiting|wait)/i;
const WAIT_FOR = /(клод|claude|деплой|deploy|ci\b|білд|билд|build|сборк|збірк|реліз|релиз|release|агент|agent)/i;

// Скільки хвилин після останнього погляду на робочі інструменти ще вважаємо, що він чекає
export const WAITING_GAP_MINUTES = 30;
// Після його «жду Claude» — довше, доки Claude взагалі з'являється, але не більше кількох годин
export const DECLARED_GAP_MINUTES = 45;
export const DECLARED_HOURS = 4;

export interface Waiting {
  waiting: boolean;
  reason: string;
}

export function isWorkApp(app: string, title: string): boolean {
  return WORK_APPS.has(app.trim().toLowerCase()) || WORK_TITLE.test(title);
}

export function saysWaiting(text: string): boolean {
  return WAIT_WORDS.test(text) && WAIT_FOR.test(text);
}

// Чисте рішення (для тестів): хвилини роботи за 45 хв, скільки хвилин тому востаннє був у робочих
// інструментах, і скільки хвилин тому він написав, що чекає (null — не писав)
export function decideWaiting(work45: number, minutesSinceWork: number | null, minutesSinceDeclared: number | null): Waiting {
  const recentWork = minutesSinceWork !== null;
  if (minutesSinceDeclared !== null && minutesSinceDeclared <= DECLARED_HOURS * 60 &&
    (minutesSinceDeclared <= DECLARED_GAP_MINUTES || (recentWork && minutesSinceWork! <= DECLARED_GAP_MINUTES))) {
    return { waiting: true, reason: "сам написав, що чекає, і досі заглядає в Claude/робочі програми" };
  }
  if (recentWork && minutesSinceWork! <= WAITING_GAP_MINUTES && work45 >= 1) {
    return { waiting: true, reason: "перемикається між грою і Claude/робочими програмами" };
  }
  return { waiting: false, reason: "" };
}

export async function measureWaiting(sql: Sql): Promise<Waiting> {
  const rows = await sql`
    select a.app, a.title, a.at, a.seconds, coalesce(p.category, '') as category
    from public.ft_recent_activity a left join public.ft_programs p on lower(p.identifier) = lower(a.app)
    where a.at + make_interval(secs => a.seconds) >= now() - interval '45 minutes'`;
  // Без гри чи іншого відволікання пропускати перевірку нема чого: працює — і Коуч його не смикає
  if (!rows.some((r) => r.category === UNPRODUCTIVE)) return { waiting: false, reason: "" };
  const now = Date.now();
  let work45 = 0;
  let lastWork: number | null = null;
  for (const r of rows) {
    if (r.category === UNPRODUCTIVE || !isWorkApp(String(r.app), String(r.title ?? ""))) continue;
    const start = new Date(r.at).getTime();
    const end = start + Number(r.seconds) * 1000;
    work45 += Math.max(0, Math.min(now, end) - Math.max(start, now - 45 * 60000)) / 60000;
    lastWork = Math.max(lastWork ?? 0, end);
  }
  const said = await sql`
    select text, created_at from public.ft_assistant_messages
    where role = 'user' and created_at > now() - make_interval(hours => ${DECLARED_HOURS})
    order by created_at desc limit 20`;
  const declared = said.find((m) => saysWaiting(String(m.text ?? "")));
  return decideWaiting(
    work45,
    lastWork === null ? null : Math.max(0, (now - lastWork) / 60000),
    declared ? (now - new Date(declared.created_at).getTime()) / 60000 : null,
  );
}
