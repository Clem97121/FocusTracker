// Довгострокова пам'ять Коуча: щоб він знав користувача за місяці й роки, а не лише за останній тиждень.
//
// Три шари, від дешевого до дорогого:
//   ft_coach_days      — цифри кожного завершеного дня (день — від пробудження, див. day.ts) (екран, продуктивне/непродуктивне, топ програм, сон, їжа).
//                        Рахує код, без моделі: раз на годину перераховує два останні дні й дозаповнює історію.
//   ft_coach_summaries — ієрархічні підсумки: тиждень (з днів і щоденника) → місяць (з тижнів) → рік (з місяців).
//                        Пише модель, по одному періоду за раз, коли більше нічого робити.
//   контекст           — компактний блок «Довгострокова картина»: норма кожної метрики за 7/30/90 днів і за весь час,
//                        що змінилось у розвагах, останні тижні, місяці й роки — кілька сотень токенів.
// Будь-який період докладно — інструмент query_history (зокрема одна програма за весь час).

import type postgres from "npm:postgres@3.4.9";
import type {
  BetaMessage,
  BetaTool,
  MessageCreateParamsNonStreaming,
} from "npm:@anthropic-ai/sdk@0.128.0/resources/beta/messages/messages";
import { addDays, estimateSleep, loadPhoneSleep } from "./body.ts";
import { localParts, userDay } from "./day.ts";

type Sql = ReturnType<typeof postgres>;
type Create = (p: MessageCreateParamsNonStreaming) => Promise<BetaMessage>;

const SLEEP_ESTIMATE_SINCE = "2026-12-14T15:30:00Z";
const PRODUCTIVE = "Продуктивні";
const UNPRODUCTIVE = "Непродуктивні";
const NEUTRAL = "Суміжні";

const REFRESH_EVERY_MINUTES = 60;
const BACKFILL_DAYS_PER_RUN = 45;
const MAX_HISTORY_DAYS = 400;
const TOP_APPS_PER_DAY = 10;
// Підсумки старші за це не пишемо (початкове заповнення не повинно коштувати десятки викликів моделі)
const MAX_BACKFILL_WEEKS = 26;
const MAX_BACKFILL_MONTHS = 12;
const SUMMARY_RETRY_MINUTES = 30;
const WEEKS_IN_CONTEXT = 4;
const MONTHS_IN_CONTEXT = 3;
// Для сну шукаємо пробудження з цього вікна, тож «зараз» для минулих днів — далеке майбутнє
const FAR_FUTURE = { date: "2999-12-31", minute: 0 };

let schemaReady = false;

export async function ensureHistorySchema(sql: Sql) {
  if (schemaReady) return;
  await sql.unsafe(`
    create table if not exists public.ft_coach_days (
      date date primary key,
      screen_min integer not null default 0,
      productive_min integer not null default 0,
      unproductive_min integer not null default 0,
      neutral_min integer not null default 0,
      sleep_min integer,
      sleep_logged boolean not null default false,
      kcal integer,
      meals integer not null default 0,
      top_apps jsonb not null default '[]',
      updated_at timestamptz not null default now()
    );
    create table if not exists public.ft_coach_summaries (
      period text not null check (period in ('week', 'month', 'year')),
      start_date date not null,
      end_date date not null,
      summary text not null,
      updated_at timestamptz not null default now(),
      primary key (period, start_date)
    );
    alter table public.ft_coach_days enable row level security;
    alter table public.ft_coach_summaries enable row level security;
    alter table public.ft_coach_days add column if not exists steps integer;
    alter table public.ft_assistant_state add column if not exists history_refreshed_at timestamptz;
    alter table public.ft_assistant_state add column if not exists summary_tried_at timestamptz;
    do $$ begin
      if to_regprocedure('public.ft_is_owner()') is not null then
        drop policy if exists ft_owner_read on public.ft_coach_days;
        create policy ft_owner_read on public.ft_coach_days for select to authenticated using (public.ft_is_owner());
        drop policy if exists ft_owner_read on public.ft_coach_summaries;
        create policy ft_owner_read on public.ft_coach_summaries for select to authenticated using (public.ft_is_owner());
      end if;
    end $$;`);
  schemaReady = true;
}

// ===================== Цифри по днях =====================

// Раз на годину: перерахувати два останні завершені дні (телефон досилає дані із запізненням)
// і дозаповнити ще не пораховані старі дні, найновіші першими
export async function refreshDays(sql: Sql, tz: string, today: string) {
  await ensureHistorySchema(sql);
  const [state] = await sql`
    select history_refreshed_at is null
           or history_refreshed_at < now() - make_interval(mins => ${REFRESH_EVERY_MINUTES}) as due
    from public.ft_assistant_state where id = 1`;
  if (!state?.due) return;
  await sql`update public.ft_assistant_state set history_refreshed_at = now() where id = 1`;

  // Оцінку сну змінено (склеювання нічних пробуджень): дні, пораховані раніше, перераховуються заново
  await sql`delete from public.ft_coach_days
    where date >= ${addDays(today, -60)}::date and sleep_logged = false and updated_at < ${SLEEP_ESTIMATE_SINCE}::timestamptz`;

  const [first] = await sql`select min(date)::text as date from public.ft_hourly_usage`;
  const start = first?.date ? maxDate(first.date, addDays(today, -MAX_HISTORY_DAYS)) : addDays(today, -2);
  const missing = await sql`
    select d::date::text as date
    from generate_series(${start}::date, ${today}::date - 3, interval '1 day') d
    where not exists (select 1 from public.ft_coach_days c where c.date = d::date)
    order by d desc limit ${BACKFILL_DAYS_PER_RUN}`;
  const dates = [...new Set([addDays(today, -1), addDays(today, -2), ...missing.map((r) => r.date as string)])];
  await computeDays(sql, tz, dates);
}

// Дні користувача починаються з пробудження (day.ts); для минулих днів беремо їхні початки
// й розкладаємо локальні моменти «YYYY-MM-DDTHH:MM» бінарним пошуком
interface DayIndex {
  starts: Map<string, string>;
  assign(local: string): string | null;
  // Кінець дня (початок наступного), локальний час
  endOf(date: string): string | null;
}

async function dayIndex(sql: Sql, tz: string, oldest: string): Promise<DayIndex> {
  const now = localParts(new Date(), tz).date;
  const span = Math.round((Date.parse(now) - Date.parse(oldest)) / 86400000) + 2;
  const day = await userDay(sql, tz, Math.min(Math.max(span, 2), MAX_HISTORY_DAYS + 2));
  const ordered = [...day.starts].sort((a, b) => a[1].localeCompare(b[1]));
  const keys = ordered.map((o) => o[1]);
  const position = (local: string) => {
    let lo = 0, hi = keys.length - 1, found = -1;
    while (lo <= hi) {
      const mid = (lo + hi) >> 1;
      if (keys[mid] <= local) {
        found = mid;
        lo = mid + 1;
      } else hi = mid - 1;
    }
    return found;
  };
  const index = new Map(ordered.map((o, i) => [o[0], i]));
  return {
    starts: day.starts,
    assign: (local) => {
      const i = position(local);
      return i < 0 ? null : ordered[i][0];
    },
    endOf: (date) => {
      const i = index.get(date);
      return i === undefined || i + 1 >= ordered.length ? null : ordered[i + 1][1];
    },
  };
}

async function computeDays(sql: Sql, tz: string, dates: string[]) {
  if (dates.length === 0) return;
  const sorted = [...dates].sort();
  const from = sorted[0];
  const to = sorted.at(-1)!;
  const wanted = new Set(dates);
  const days = await dayIndex(sql, tz, from);

  // Програми за годинами; година належить дню, який почався до її кінця (як у describeWeek). Службові не рахуємо
  const hourly = await sql`
    select h.date::text as date, h.hour, h.app_name as app, coalesce(p.category, ${NEUTRAL}) as category,
           sum(h.total_seconds)::float as seconds
    from public.ft_hourly_usage h left join public.ft_programs p on p.identifier = h.app_name
    where h.date between ${from}::date and ${to}::date + 1
      and not coalesce(p.is_hidden, false)
    group by h.date, h.hour, h.app_name, p.category`;
  const totals = new Map<string, { date: string; app: string; category: string; seconds: number }>();
  for (const r of hourly) {
    const date = days.assign(`${r.date}T${String(r.hour).padStart(2, "0")}:59`);
    if (!date) continue;
    const key = `${date}|${r.app}`;
    const t = totals.get(key) ?? { date, app: r.app, category: r.category, seconds: 0 };
    t.seconds += Number(r.seconds);
    totals.set(key, t);
  }
  const usage = [...totals.values()];

  // Хвилини присутності (бітові карти, див. describeToday в index.ts); хвилина — один раз на всі пристрої
  const bitmaps = await sql`
    select date::text as date, minutes from public.ft_activity
    where date between ${addDays(from, -1)}::date and ${addDays(to, 1)}::date`;
  const merged = new Map<string, Uint8Array>();
  for (const b of bitmaps) {
    const target = merged.get(b.date) ?? new Uint8Array(180);
    const bytes = b.minutes as Uint8Array;
    for (let i = 0; i < 180 && i < bytes.length; i++) target[i] |= bytes[i];
    merged.set(b.date, target);
  }

  const sleepLogged = await sql`
    select date::text as date, (extract(epoch from wake_at - bed_at) / 60)::int as minutes
    from public.ft_sleep where date between ${from}::date and ${to}::date`;
  const phoneSleep = await loadPhoneSleep(sql, tz, from, to);
  // Кроки — за календарний день (так їх рахує Health Connect)
  const stepsByDay = new Map<string, number>();
  try {
    for (const r of await sql`
      select date::text as date, max(steps)::int as steps from public.ft_health_steps
      where date between ${from}::date and ${to}::date group by date`) {
      stepsByDay.set(r.date as string, Number(r.steps));
    }
  } catch {
    // таблиці ще немає
  }
  const mealRows = await sql`
    select to_char(at at time zone ${tz}, 'YYYY-MM-DD"T"HH24:MI') as local, kcal
    from public.ft_meals
    where (at at time zone ${tz})::date between ${from}::date and ${to}::date + 1`;
  const meals: { date: string; kcal: number | null; n: number }[] = [];
  for (const m of mealRows) {
    const date = days.assign(m.local);
    if (!date) continue;
    let row = meals.find((x) => x.date === date);
    if (!row) meals.push(row = { date, kcal: null, n: 0 });
    row.n++;
    if (m.kcal !== null) row.kcal = (row.kcal ?? 0) + Number(m.kcal);
  }

  const byDay = new Map<string, { app: string; category: string; seconds: number }[]>();
  for (const u of usage) {
    if (!wanted.has(u.date)) continue;
    const list = byDay.get(u.date) ?? [];
    list.push({ app: u.app, category: u.category, seconds: Number(u.seconds) });
    byDay.set(u.date, list);
  }
  const loggedByDay = new Map(sleepLogged.map((r) => [r.date as string, Number(r.minutes)]));
  const mealsByDay = new Map(meals.map((r) => [r.date, r]));

  for (const date of dates) {
    const apps = (byDay.get(date) ?? []).sort((a, b) => b.seconds - a.seconds);
    const sum = (category: string) =>
      Math.round(apps.filter((a) => a.category === category).reduce((s, a) => s + a.seconds, 0) / 60);
    const productive = sum(PRODUCTIVE);
    const unproductive = sum(UNPRODUCTIVE);
    const neutral = Math.round(apps.reduce((s, a) => s + a.seconds, 0) / 60) - productive - unproductive;

    // Хвилини присутності від початку цього дня до початку наступного
    let screen = 0;
    const start = days.starts.get(date);
    const end = days.endOf(date);
    if (start && end) {
      for (let d = start.slice(0, 10), m = toMinute(start); `${d}T${clock(m)}` < end;) {
        const bitmap = merged.get(d);
        if (bitmap && bitmap[m >> 3] & (1 << (m & 7))) screen++;
        if (++m === 1440) {
          m = 0;
          d = addDays(d, 1);
        }
      }
    }

    const logged = loggedByDay.get(date);
    const phone = phoneSleep.get(date);
    const estimated = logged === undefined && !phone ? estimateSleep(merged, date, FAR_FUTURE) : null;
    const sleep = logged ?? (phone ? phone.asleep ?? phone.minutes : null) ?? (estimated ? estimated.minutes : null);
    const steps = stepsByDay.get(date) ?? null;
    const meal = mealsByDay.get(date);
    const top = apps.slice(0, TOP_APPS_PER_DAY)
      .map((a) => ({ app: a.app, category: a.category, min: Math.round(a.seconds / 60) }))
      .filter((a) => a.min > 0);

    await sql`
      insert into public.ft_coach_days
        (date, screen_min, productive_min, unproductive_min, neutral_min, sleep_min, sleep_logged, kcal, meals, top_apps, steps, updated_at)
      values (${date}::date, ${screen}, ${productive}, ${unproductive}, ${neutral}, ${sleep}, ${logged !== undefined},
              ${meal?.kcal ?? null}, ${meal?.n ?? 0}, ${sql.json(top)}, ${steps}, now())
      on conflict (date) do update set
        screen_min = excluded.screen_min, productive_min = excluded.productive_min,
        unproductive_min = excluded.unproductive_min, neutral_min = excluded.neutral_min,
        sleep_min = excluded.sleep_min, sleep_logged = excluded.sleep_logged, kcal = excluded.kcal,
        meals = excluded.meals, top_apps = excluded.top_apps, steps = excluded.steps, updated_at = now()`;
  }
}

// ===================== Контекст =====================

interface DayRow {
  date: string;
  screen_min: number;
  productive_min: number;
  unproductive_min: number;
  sleep_min: number | null;
  kcal: number | null;
  steps: number | null;
}

export async function describeLongTerm(sql: Sql, today: string): Promise<string> {
  await ensureHistorySchema(sql);
  const days = (await sql`
    select date::text as date, screen_min, productive_min, unproductive_min, sleep_min, kcal, steps
    from public.ft_coach_days where date < ${today}::date order by date`) as unknown as DayRow[];

  const out = ["## Довгострокова картина",
    "Це вся історія, а не лише останній тиждень: порівнюй сьогодні й тиждень з його звичайною нормою, " +
    "помічай тренди за місяці. Будь-який період чи програму за весь час — query_history, події — search_journal."];

  if (days.length === 0) {
    out.push("(історія ще рахується)");
  } else {
    const active = days.filter((d) => d.screen_min > 0);
    out.push(`Середнє на день (7 дн · 30 дн · 90 дн · весь час: ${active.length} дн з ${active[0]?.date ?? days[0].date}):`);
    const metric = (label: string, pick: (d: DayRow) => number | null, format: (n: number) => string, rows: DayRow[]) => {
      const windows = [7, 30, 90, Infinity].map((n) => {
        const since = n === Infinity ? "0000-00-00" : addDays(today, -n);
        const values = rows.filter((d) => d.date >= since).map(pick).filter((v): v is number => v !== null);
        return values.length === 0 ? "—" : format(values.reduce((s, v) => s + v, 0) / values.length);
      });
      out.push(`- ${label}: ${windows.join(" · ")}`);
    };
    metric("за пристроями", (d) => d.screen_min, hm, active);
    metric("продуктивне", (d) => d.productive_min, hm, active);
    metric("непродуктивне", (d) => d.unproductive_min, hm, active);
    metric("сон", (d) => d.sleep_min, hm, days);
    metric("кроки (дні з даними)", (d) => d.steps, (n) => `${Math.round(n)}`, days);
    metric("їжа (дні з записами)", (d) => d.kcal, (n) => `${Math.round(n)} ккал`, days);

    // Розваги: що зросло чи впало за останні 30 днів порівняно з попередніми 30
    const shifts = await sql`
      with apps as (
        select c.date, a->>'app' as app, (a->>'min')::int as min
        from public.ft_coach_days c, jsonb_array_elements(c.top_apps) a
        where a->>'category' = ${UNPRODUCTIVE} and c.date >= ${today}::date - 60 and c.date < ${today}::date)
      select app,
             coalesce(sum(min) filter (where date >= ${today}::date - 30), 0)::int as recent,
             coalesce(sum(min) filter (where date < ${today}::date - 30), 0)::int as before
      from apps group by app
      order by recent desc limit 6`;
    if (shifts.length > 0) {
      out.push("Розваги разом за останні 30 днів (у дужках — за попередні 30): " +
        shifts.map((s) => `${s.app} ${hm(Number(s.recent))} (${hm(Number(s.before))})`).join(", "));
    }
  }

  const summaries = await sql`
    (select period, start_date::text as "start", end_date::text as "end", summary from public.ft_coach_summaries
      where period = 'year' order by start_date)
    union all
    (select period, start_date::text, end_date::text, summary from public.ft_coach_summaries
      where period = 'month' order by start_date desc limit ${MONTHS_IN_CONTEXT})
    union all
    (select period, start_date::text, end_date::text, summary from public.ft_coach_summaries
      where period = 'week' order by start_date desc limit ${WEEKS_IN_CONTEXT})`;
  for (const [period, title] of [["year", "Роки"], ["month", "Останні місяці"], ["week", "Останні тижні"]]) {
    const list = summaries.filter((s) => s.period === period).sort((a, b) => a.start < b.start ? -1 : 1);
    if (list.length === 0) continue;
    out.push(`### ${title}`);
    for (const s of list) out.push(`- ${label(period, s.start, s.end)}: ${s.summary}`);
  }
  return out.join("\n");
}

// ===================== Ієрархічні підсумки =====================

interface Period {
  period: "week" | "month" | "year";
  start: string;
  end: string;
}

// Найстаріший завершений період без підсумку, за який є дані: спершу тижні, потім місяці, потім роки,
// щоб місяць будувався з уже готових тижнів
async function nextPeriod(sql: Sql, today: string): Promise<Period | null> {
  const [first] = await sql`
    select least((select min(date) from public.ft_coach_days where screen_min > 0),
                 (select min(date) from public.ft_coach_journal))::text as date`;
  if (!first?.date) return null;
  const have = new Set((await sql`select period || ':' || start_date::text as key from public.ft_coach_summaries`)
    .map((r) => r.key as string));

  const candidates: Period[] = [];
  const thisWeek = mondayOf(today);
  for (let start = maxDate(mondayOf(first.date), addDays(thisWeek, -7 * MAX_BACKFILL_WEEKS)); start < thisWeek; start = addDays(start, 7)) {
    candidates.push({ period: "week", start, end: addDays(start, 6) });
  }
  const thisMonth = today.slice(0, 7) + "-01";
  for (let start = maxDate(first.date.slice(0, 7) + "-01", addMonths(thisMonth, -MAX_BACKFILL_MONTHS)); start < thisMonth; start = addMonths(start, 1)) {
    candidates.push({ period: "month", start, end: addDays(addMonths(start, 1), -1) });
  }
  const thisYear = today.slice(0, 4) + "-01-01";
  for (let start = first.date.slice(0, 4) + "-01-01"; start < thisYear; start = addMonths(start, 12)) {
    candidates.push({ period: "year", start, end: addDays(addMonths(start, 12), -1) });
  }
  for (const c of candidates) {
    if (have.has(`${c.period}:${c.start}`)) continue;
    const [data] = await sql`
      select exists (select 1 from public.ft_coach_days where date between ${c.start}::date and ${c.end}::date and screen_min > 0)
          or exists (select 1 from public.ft_coach_journal where date between ${c.start}::date and ${c.end}::date) as has_data`;
    if (data?.has_data) return c;
  }
  return null;
}

export async function summaryDue(sql: Sql, today: string): Promise<boolean> {
  await ensureHistorySchema(sql);
  const [state] = await sql`
    select summary_tried_at is null
           or summary_tried_at < now() - make_interval(mins => ${SUMMARY_RETRY_MINUTES}) as due
    from public.ft_assistant_state where id = 1`;
  if (!state?.due) return false;
  return (await nextPeriod(sql, today)) !== null;
}

const summaryTool: BetaTool = {
  name: "write_summary",
  description: "Записати підсумок періоду в довгострокову пам'ять.",
  input_schema: {
    type: "object",
    properties: { summary: { type: "string", description: "Підсумок періоду" } },
    required: ["summary"],
    additionalProperties: false,
  },
};

const SUMMARY_INSTRUCTIONS = `Ти пишеш довгострокову пам'ять особистого коуча про користувача FocusTracker.
За даними нижче напиши підсумок періоду, який через місяці допоможе згадати, яким цей період був.
Лише факти й цифри, без порад і моралі: скільки продуктивного часу і на що саме (проєкти, навчання, робота),
розваги (які ігри чи сервіси й скільки), сон і їжа, якщо відомі, важливі події, настрій і рішення зі щоденника,
що змінилося порівняно з попереднім періодом. Тиждень — 3–5 речень, місяць — 4–6, рік — до 10.
Пиши мовою щоденника (за замовчуванням українською). Виклич write_summary один раз.`;

// Написати один підсумок; повертає назву періоду або null, якщо писати нічого
export async function summarizeNext(
  sql: Sql, model: string, goals: string, create: Create, today: string,
): Promise<string | null> {
  await sql`update public.ft_assistant_state set summary_tried_at = now() where id = 1`;
  const p = await nextPeriod(sql, today);
  if (!p) return null;

  const parts = [`## Період: ${label(p.period, p.start, p.end)} (${p.start} — ${p.end})`,
    `## Поточні цілі користувача (для розуміння, що для нього продуктивне)\n${goals || "(не задані)"}`];
  parts.push("## Цифри періоду (середнє на день)\n" + await aggregate(sql, p.start, p.end));

  if (p.period === "week") {
    parts.push("## Дні\n" + await dayLines(sql, p.start, p.end));
    const journal = await sql`
      select date::text as date, summary from public.ft_coach_journal
      where date between ${p.start}::date and ${p.end}::date order by date`;
    parts.push("## Щоденник\n" + (journal.map((j) => `- ${j.date}: ${j.summary}`).join("\n") || "(записів немає)"));
  } else {
    const lower = p.period === "month" ? "week" : "month";
    const children = await sql`
      select start_date::text as "start", end_date::text as "end", summary from public.ft_coach_summaries
      where period = ${lower} and start_date <= ${p.end}::date and end_date >= ${p.start}::date order by start_date`;
    parts.push(`## Підсумки ${lower === "week" ? "тижнів" : "місяців"}\n` +
      (children.map((c) => `- ${label(lower, c.start, c.end)}: ${c.summary}`).join("\n") || "(немає)"));
    if (p.period === "month" && children.length === 0) {
      const journal = await sql`
        select date::text as date, summary from public.ft_coach_journal
        where date between ${p.start}::date and ${p.end}::date order by date`;
      if (journal.length) parts.push("## Щоденник\n" + journal.map((j) => `- ${j.date}: ${j.summary}`).join("\n"));
    }
  }
  const [previous] = await sql`
    select start_date::text as "start", end_date::text as "end", summary from public.ft_coach_summaries
    where period = ${p.period} and start_date < ${p.start}::date order by start_date desc limit 1`;
  if (previous) parts.push(`## Попередній період (${label(p.period, previous.start, previous.end)})\n${previous.summary}`);

  const response = await create({
    model,
    max_tokens: 3000,
    system: SUMMARY_INSTRUCTIONS,
    tools: [summaryTool],
    tool_choice: { type: "tool", name: summaryTool.name },
    messages: [{ role: "user", content: parts.join("\n\n") }],
    output_config: { effort: "low" },
  } as MessageCreateParamsNonStreaming);

  const call = response.content.find((b) => b.type === "tool_use" && b.name === summaryTool.name);
  const text = call && call.type === "tool_use"
    ? String((call.input as { summary?: unknown }).summary ?? "")
    : response.content.map((b) => b.type === "text" ? b.text : "").join(" ");
  const summary = text.replace(/\\n/g, "\n").trim();
  if (!summary) throw new Error(`Модель не написала підсумок (${p.period} ${p.start}).`);
  await sql`
    insert into public.ft_coach_summaries (period, start_date, end_date, summary)
    values (${p.period}, ${p.start}::date, ${p.end}::date, ${summary})
    on conflict (period, start_date) do update set summary = excluded.summary, end_date = excluded.end_date, updated_at = now()`;
  return `${p.period} ${p.start}`;
}

async function aggregate(sql: Sql, from: string, to: string): Promise<string> {
  const [a] = await sql`
    select count(*) filter (where screen_min > 0)::int as days,
           avg(screen_min) filter (where screen_min > 0) as screen,
           avg(productive_min) filter (where screen_min > 0) as productive,
           avg(unproductive_min) filter (where screen_min > 0) as unproductive,
           avg(sleep_min) as sleep, avg(kcal) as kcal
    from public.ft_coach_days where date between ${from}::date and ${to}::date`;
  const top = await sql`
    select a->>'app' as app, a->>'category' as category, sum((a->>'min')::int)::int as min
    from public.ft_coach_days c, jsonb_array_elements(c.top_apps) a
    where c.date between ${from}::date and ${to}::date
    group by 1, 2 order by 3 desc limit 10`;
  if (!a || a.days === 0) return "(даних з пристроїв немає)";
  const avg = (v: unknown) => v === null ? "—" : hm(Number(v));
  return `Днів з даними: ${a.days}. За пристроями ${avg(a.screen)}, продуктивне ${avg(a.productive)}, ` +
    `непродуктивне ${avg(a.unproductive)}, сон ${avg(a.sleep)}` +
    (a.kcal === null ? "" : `, їжа ~${Math.round(Number(a.kcal))} ккал`) +
    `\nТоп програм за період (разом): ${top.map((t) => `${t.app} [${t.category}] ${hm(Number(t.min))}`).join(", ")}`;
}

async function dayLines(sql: Sql, from: string, to: string): Promise<string> {
  const rows = await sql`
    select date::text as date, screen_min, productive_min, unproductive_min, sleep_min, kcal, top_apps
    from public.ft_coach_days where date between ${from}::date and ${to}::date order by date`;
  if (rows.length === 0) return "(немає)";
  return rows.map((r) => {
    const top = (r.top_apps as { app: string; min: number }[]).slice(0, 4).map((t) => `${t.app} ${hm(t.min)}`).join(", ");
    return `- ${r.date} ${weekday(r.date)}: екран ${hm(r.screen_min)}, продукт. ${hm(r.productive_min)}, ` +
      `непрод. ${hm(r.unproductive_min)}, сон ${r.sleep_min === null ? "?" : hm(r.sleep_min)}` +
      (r.kcal === null ? "" : `, ${r.kcal} ккал`) + `; топ: ${top || "—"}`;
  }).join("\n");
}

// ===================== Інструмент =====================

export const historyTools: BetaTool[] = [{
  name: "query_history",
  description: "Історія користувача за будь-який період (хоч за рік): середні на день — час за пристроями, " +
    "продуктивне/непродуктивне, сон, їжа, топ програм — і підсумки тижнів/місяців. Із параметром app — " +
    "скільки часу в конкретній програмі чи сайті (напр. «dota», «YouTube») за періодами.",
  input_schema: {
    type: "object",
    properties: {
      from: { type: "string", description: "Дата від, YYYY-MM-DD" },
      to: { type: "string", description: "Дата до включно, YYYY-MM-DD" },
      group: { type: "string", enum: ["day", "week", "month"], description: "Розбивка (за замовчуванням — за довжиною періоду)" },
      app: { type: "string", description: "Частина назви програми чи сайту (необов'язково)" },
    },
    required: ["from", "to"],
    additionalProperties: false,
  },
}];

export async function executeHistoryTool(
  sql: Sql, name: string, input: Record<string, unknown>, tz: string,
): Promise<string | null> {
  if (name !== "query_history") return null;
  await ensureHistorySchema(sql);
  const date = (v: unknown) => /^\d{4}-\d{2}-\d{2}$/.test(String(v)) ? String(v) : null;
  const from = date(input.from);
  const to = date(input.to);
  if (!from || !to || from > to) throw new Error("Потрібні from і to у форматі YYYY-MM-DD, from ≤ to.");
  const span = (Date.parse(to) - Date.parse(from)) / 86400000 + 1;
  const group = ["day", "week", "month"].includes(String(input.group))
    ? String(input.group)
    : span <= 31 ? "day" : span <= 200 ? "week" : "month";
  const app = String(input.app ?? "").trim();

  if (app) {
    // Межі днів — від пробудження, як усюди; що старше за відомі дні — за календарною датою
    const days = await dayIndex(sql, tz, from);
    const rows = await sql`
      select h.date::text as date, h.hour, h.app_name as app, sum(h.total_seconds)::float as seconds
      from public.ft_hourly_usage h
      where h.date between ${from}::date and ${to}::date + 1 and h.app_name ilike ${"%" + app + "%"}
      group by 1, 2, 3`;
    const buckets = new Map<string, number>();
    for (const r of rows) {
      const date = days.assign(`${r.date}T${String(r.hour).padStart(2, "0")}:59`) ?? r.date;
      if (date < from || date > to) continue;
      const bucket = group === "day" ? date : group === "week" ? mondayOf(date) : date.slice(0, 7) + "-01";
      buckets.set(bucket, (buckets.get(bucket) ?? 0) + Number(r.seconds));
    }
    if (buckets.size === 0) return `«${app}» за ${from} — ${to} не знайдено.`;
    const total = [...buckets.values()].reduce((s, v) => s + v, 0);
    const names = [...new Set(rows.map((r) => r.app))].join(", ");
    return `Програми: ${names}. Разом ${hm(total / 60)}, у середньому ${hm(total / 60 / span)} на день.\n` +
      [...buckets].sort((a, b) => a[0] < b[0] ? -1 : 1).slice(-62).map(([b, s]) => `${b}: ${hm(s / 60)}`).join("\n");
  }

  const rows = await sql`
    select date_trunc(${group}::text, date::timestamp)::date::text as bucket,
           count(*) filter (where screen_min > 0)::int as days,
           avg(screen_min) filter (where screen_min > 0) as screen,
           avg(productive_min) filter (where screen_min > 0) as productive,
           avg(unproductive_min) filter (where screen_min > 0) as unproductive,
           avg(sleep_min) as sleep, avg(kcal) as kcal
    from public.ft_coach_days where date between ${from}::date and ${to}::date
    group by 1 order by 1`;
  const avg = (v: unknown) => v === null ? "—" : hm(Number(v));
  const lines = [`Середнє на день (екран / продуктивне / непродуктивне / сон / ккал), розбивка: ${group}`];
  for (const r of rows.slice(-62)) {
    lines.push(`${r.bucket} (${r.days} дн): ${avg(r.screen)} / ${avg(r.productive)} / ${avg(r.unproductive)} / ` +
      `${avg(r.sleep)} / ${r.kcal === null ? "—" : Math.round(Number(r.kcal))}`);
  }
  if (rows.length === 0) lines.push("(даних за період немає; сьогоднішній день сюди не входить)");
  lines.push("", await aggregate(sql, from, to));
  const summaries = await sql`
    select period, start_date::text as "start", end_date::text as "end", summary from public.ft_coach_summaries
    where start_date <= ${to}::date and end_date >= ${from}::date
      and period = ${span > 200 ? "month" : "week"}
    order by start_date limit 12`;
  if (summaries.length) {
    lines.push("", "Підсумки:", ...summaries.map((s) => `- ${label(s.period, s.start, s.end)}: ${s.summary}`));
  }
  return lines.join("\n");
}

// ===================== Дати =====================

function hm(minutes: number): string {
  const m = Math.round(minutes);
  return m >= 60 ? `${Math.floor(m / 60)} год ${m % 60} хв` : `${m} хв`;
}

function weekday(date: string): string {
  return new Date(`${date}T12:00:00Z`).toLocaleDateString("uk-UA", { weekday: "short", timeZone: "UTC" });
}

function label(period: string, start: string, end: string): string {
  if (period === "year") return start.slice(0, 4);
  if (period === "month") {
    return new Date(`${start}T12:00:00Z`).toLocaleDateString("uk-UA", { month: "long", year: "numeric", timeZone: "UTC" });
  }
  return `тиждень ${start.slice(8, 10)}.${start.slice(5, 7)}–${end.slice(8, 10)}.${end.slice(5, 7)}.${end.slice(0, 4)}`;
}

function toMinute(local: string): number {
  return Number(local.slice(11, 13)) * 60 + Number(local.slice(14, 16));
}

function clock(minute: number): string {
  return `${String(Math.floor(minute / 60)).padStart(2, "0")}:${String(minute % 60).padStart(2, "0")}`;
}

function mondayOf(date: string): string {
  const day = new Date(`${date}T12:00:00Z`).getUTCDay(); // 0 — неділя
  return addDays(date, -((day + 6) % 7));
}

function addMonths(date: string, months: number): string {
  const t = new Date(`${date.slice(0, 7)}-01T00:00:00Z`);
  t.setUTCMonth(t.getUTCMonth() + months);
  return t.toISOString().slice(0, 10);
}

function maxDate(a: string, b: string): string {
  return a > b ? a : b;
}
