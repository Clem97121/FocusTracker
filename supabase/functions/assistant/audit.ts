// Перевірка статистики дня й хронологія.
//
// Лічильник часу інколи рахує те, що не було реальним використанням: вікно просто лишилось відкритим
// (напр. FocusTracker на ноуті 6 годин без жодного натискання), YouTube на телефоні грав, поки він засинав.
// Код знаходить підозрілі місця (мало вводу відносно лічильника; використання впритул до сну чи вже під час сну),
// а Коуч вирішує, що з цього не враховувати (mark_invalid). Позначені години лежать у ft_usage_invalid, і всі цифри
// Коуча (сьогодні, 7 днів, довгострокова пам'ять, задачі за часом у програмах) беруть дані з ft_usage_valid.
//
// Хронологія дня — для користувача, щоб він сам міг перевірити: що в який час робив на кожному пристрої.
// На ПК — по вікнах (ft_recent_activity, тримається 36 год), на телефоні й там, де вікон немає, — по годинах.
// Час — локальний рядок «YYYY-MM-DDTHH:MM».

import type postgres from "npm:postgres@3.4.9";
import type { BetaTool } from "npm:@anthropic-ai/sdk@0.128.0/resources/beta/messages/messages";
import { addDays } from "./body.ts";
import { userDay } from "./day.ts";

type Sql = ReturnType<typeof postgres>;

export const TIMELINE_MARK = "🕒";
// Вікна з ПК у хмарі тримаються стільки, щоб вистачило на весь день до вечірнього підсумку й ранкової перевірки
export const RECENT_KEEP_HOURS = 36;
const MIN_SEGMENT_SECONDS = 5 * 60;
const MERGE_GAP_MINUTES = 3;
const MIN_HOUR_APP_SECONDS = 2 * 60;
const MAX_TIMELINE_LINES = 160;
// Підозріло: за годину лічильник ≥ 10 хв, а вводу (клавіатура, миша) — менше 30 % від нього; разом ≥ 30 хв
const IDLE_MIN_HOUR_SECONDS = 10 * 60;
const IDLE_MAX_ACTIVE_SHARE = 0.3;
const IDLE_MIN_RUN_SECONDS = 30 * 60;
// Перед сном: безперервне використання однієї програми, що закінчилось за стільки хвилин до засинання
const BEFORE_SLEEP_MINUTES = 60;
const BEFORE_SLEEP_MIN_RUN_SECONDS = 30 * 60;
const MAX_MARK_HOURS = 24;

let schemaReady = false;

export async function ensureAuditSchema(sql: Sql) {
  if (schemaReady) return;
  await sql.unsafe(`
    create table if not exists public.ft_usage_invalid (
      device_id uuid not null,
      app_name text not null,
      date date not null,
      hour integer not null check (hour between 0 and 23),
      keep text not null check (keep in ('active', 'none')),
      reason text not null default '',
      created_at timestamptz not null default now(),
      primary key (device_id, app_name, date, hour)
    );
    alter table public.ft_usage_invalid enable row level security;
    create or replace view public.ft_usage_valid with (security_invoker = true) as
      select h.device_id, h.app_name, h.date, h.hour,
             case i.keep when 'none' then 0 when 'active' then least(h.total_seconds, h.active_seconds) else h.total_seconds end
               as total_seconds,
             case i.keep when 'none' then 0 else h.active_seconds end as active_seconds,
             h.updated_at
      from public.ft_hourly_usage h
      left join public.ft_usage_invalid i
        on i.device_id = h.device_id and i.app_name = h.app_name and i.date = h.date and i.hour = h.hour;
    do $$ begin
      if to_regprocedure('public.ft_is_owner()') is not null then
        drop policy if exists ft_owner_read on public.ft_usage_invalid;
        create policy ft_owner_read on public.ft_usage_invalid for select to authenticated using (public.ft_is_owner());
      end if;
    end $$;`);
  schemaReady = true;
}

// ===================== Дані дня =====================

interface HourRow {
  device: string;
  app: string;
  slot: string; // «YYYY-MM-DDTHH»
  total: number;
  active: number;
  keep: "active" | "none" | null;
  reason: string;
}

interface Segment {
  device: string;
  app: string;
  start: number; // хвилини (див. toMin)
  end: number;
  seconds: number;
  titles: Map<string, number>;
}

interface DayData {
  start: string;
  end: string;
  devices: Map<string, string>;
  hours: HourRow[];
  recent: Segment[];
  presence: Map<string, Uint8Array>; // «device|date» → бітова карта хвилин
}

async function loadDay(sql: Sql, tz: string, start: string, end: string): Promise<DayData> {
  await ensureAuditSchema(sql);
  const first = start.slice(0, 10);
  const last = end.slice(0, 10);
  const devices = new Map<string, string>();
  for (const d of await sql`select device_id::text as id, name from public.ft_devices`) devices.set(d.id, d.name);

  const hours: HourRow[] = [];
  for (const r of await sql`
    select h.device_id::text as device, h.app_name as app, h.date::text as date, h.hour,
           h.total_seconds::float8 as total, h.active_seconds::float8 as active, i.keep, i.reason
    from public.ft_hourly_usage h
    left join public.ft_programs p on p.identifier = h.app_name
    left join public.ft_usage_invalid i
      on i.device_id = h.device_id and i.app_name = h.app_name and i.date = h.date and i.hour = h.hour
    where h.date between ${first}::date and ${last}::date and not coalesce(p.is_hidden, false)`) {
    const slot = `${r.date}T${pad(Number(r.hour))}`;
    // Година перетинається з [start, end)
    if (`${slot}:59` < start || `${slot}:00` >= end) continue;
    hours.push({
      device: r.device, app: r.app, slot, total: Number(r.total), active: Number(r.active),
      keep: r.keep ?? null, reason: r.reason ?? "",
    });
  }

  const rows = await sql`
    select device_id::text as device, app, title, seconds::float8 as seconds,
           to_char(at at time zone ${tz}, 'YYYY-MM-DD"T"HH24:MI') as at
    from public.ft_recent_activity
    where (at at time zone ${tz}) < ${end}::timestamp
      and (at at time zone ${tz}) + make_interval(secs => seconds) > ${start}::timestamp
    order by device_id, at`;
  const recent: Segment[] = [];
  for (const r of rows) {
    const s = Math.max(toMin(r.at), toMin(start));
    const e = Math.min(toMin(r.at) + Math.max(1, Math.round(Number(r.seconds) / 60)), toMin(end));
    if (e <= s) continue;
    const prev = recent.at(-1);
    if (prev && prev.device === r.device && prev.app === r.app && s - prev.end <= MERGE_GAP_MINUTES) {
      prev.end = Math.max(prev.end, e);
      prev.seconds += Number(r.seconds);
      prev.titles.set(r.title, (prev.titles.get(r.title) ?? 0) + Number(r.seconds));
    } else {
      recent.push({ device: r.device, app: r.app, start: s, end: e, seconds: Number(r.seconds), titles: new Map([[r.title, Number(r.seconds)]]) });
    }
  }

  const presence = new Map<string, Uint8Array>();
  for (const b of await sql`
    select device_id::text as device, date::text as date, minutes from public.ft_activity
    where date between ${first}::date and ${last}::date`) {
    presence.set(`${b.device}|${b.date}`, b.minutes as Uint8Array);
  }
  return { start, end, devices, hours, recent, presence };
}

// ===================== Хронологія =====================

export async function dayTimeline(sql: Sql, tz: string, start: string, end: string): Promise<string> {
  const data = await loadDay(sql, tz, start, end);
  return buildTimeline(data);
}

function buildTimeline(data: DayData): string {
  const name = (id: string) => data.devices.get(id) ?? "?";
  const invalid = new Map(data.hours.filter((h) => h.keep).map((h) => [`${h.device}|${h.app}|${h.slot}`, h]));
  const entries: { at: number; text: string; seconds: number }[] = [];

  // ПК: години, де є вікна, показуємо по вікнах
  const covered = new Set<string>();
  const byDevice = new Map<string, Segment[]>();
  for (const s of data.recent) {
    for (let m = s.start; m < s.end; m += 60 - (m % 60)) covered.add(`${s.device}|${fromMin(m).slice(0, 13)}`);
    covered.add(`${s.device}|${fromMin(s.end - 1).slice(0, 13)}`);
    const list = byDevice.get(s.device) ?? [];
    list.push(s);
    byDevice.set(s.device, list);
  }
  for (const [device, segments] of byDevice) {
    // Короткі перемикання підряд складаємо в один блок «вперемішку»
    let mixed: Segment[] = [];
    const flush = () => {
      const seconds = mixed.reduce((s, x) => s + x.seconds, 0);
      if (seconds >= MIN_SEGMENT_SECONDS) {
        const apps = new Map<string, number>();
        for (const x of mixed) apps.set(x.app, (apps.get(x.app) ?? 0) + x.seconds);
        const top = [...apps].sort((a, b) => b[1] - a[1]).slice(0, 4).map(([a]) => a).join(", ");
        const s = mixed[0].start, e = mixed.at(-1)!.end;
        entries.push({ at: s, seconds, text: `${span(s, e)} (${dur(seconds)}) ${name(device)}: вперемішку ${top}` });
      }
      mixed = [];
    };
    for (const s of segments) {
      if (s.seconds < MIN_SEGMENT_SECONDS) {
        if (mixed.length > 0 && s.start - mixed.at(-1)!.end > MERGE_GAP_MINUTES) flush();
        mixed.push(s);
        continue;
      }
      flush();
      const title = [...s.titles].sort((a, b) => b[1] - a[1])[0]?.[0] ?? "";
      const mark = invalid.get(`${device}|${s.app}|${fromMin(s.start).slice(0, 13)}`);
      entries.push({
        at: s.start, seconds: s.seconds,
        text: `${span(s.start, s.end)} (${dur(s.seconds)}) ${name(device)}: ${s.app}${title ? " — " + title : ""}${markText(mark)}`,
      });
    }
    flush();
  }

  // Телефон і години без вікон — по годинах
  const slots = new Map<string, HourRow[]>();
  for (const h of data.hours) {
    if (covered.has(`${h.device}|${h.slot}`)) continue;
    const key = `${h.device}|${h.slot}`;
    const list = slots.get(key) ?? [];
    list.push(h);
    slots.set(key, list);
  }
  // Сусідні години з тими самими програмами складаємо в один рядок (напр. 6 годин відкритого вікна)
  const blocks: { device: string; s: number; e: number; apps: HourRow[] }[] = [];
  for (const [key, list] of [...slots].sort((a, b) => a[0].localeCompare(b[0]))) {
    const [device, slot] = key.split("|");
    const apps = list.filter((h) => h.total >= MIN_HOUR_APP_SECONDS).sort((a, b) => b.total - a.total).slice(0, 5);
    if (apps.length === 0 || list.reduce((s, h) => s + h.total, 0) < 3 * 60) continue;
    const s = Math.max(toMin(`${slot}:00`), toMin(data.start));
    const e = Math.min(toMin(`${slot}:00`) + 60, toMin(data.end));
    const last = blocks.at(-1);
    const names = (l: HourRow[]) => l.map((h) => h.app + "|" + (h.keep ?? "")).sort().join(",");
    if (last && last.device === device && last.e === s && names(last.apps) === names(apps)) {
      last.e = e;
      for (const h of apps) {
        const same = last.apps.find((x) => x.app === h.app)!;
        last.apps[last.apps.indexOf(same)] = { ...same, total: same.total + h.total, active: same.active + h.active };
      }
    } else {
      blocks.push({ device, s, e, apps: apps.map((h) => ({ ...h })) });
    }
  }
  for (const b of blocks) {
    entries.push({
      at: b.s, seconds: b.apps.reduce((s, h) => s + h.total, 0),
      text: `${span(b.s, b.e)} ${name(b.device)}: ` +
        b.apps.map((h) => `${h.app} ${dur(h.total)}${h.active < h.total * IDLE_MAX_ACTIVE_SHARE && h.total >= IDLE_MIN_HOUR_SECONDS ? ` (з вводом ${dur(h.active)})` : ""}${markText(h)}`).join(", "),
    });
  }

  // Найкоротші записи відкидаємо, якщо день дуже строкатий
  let shown = entries;
  if (shown.length > MAX_TIMELINE_LINES) {
    const keep = new Set([...shown].sort((a, b) => b.seconds - a.seconds).slice(0, MAX_TIMELINE_LINES));
    shown = shown.filter((e) => keep.has(e));
  }
  shown.sort((a, b) => a.at - b.at);
  // Коли день переходить за північ — позначка дати
  const lines: string[] = [];
  let date = fromMin(toMin(data.start)).slice(0, 10);
  for (const e of shown) {
    const d = fromMin(e.at).slice(0, 10);
    if (d !== date) lines.push(`— ${d.slice(8, 10)}.${d.slice(5, 7)} —`);
    date = d;
    lines.push(e.text);
  }

  const head: string[] = [];
  for (const device of new Set(data.hours.map((h) => h.device))) {
    const rows = data.hours.filter((h) => h.device === device);
    const raw = rows.reduce((s, h) => s + h.total, 0);
    const counted = rows.reduce((s, h) => s + (h.keep === "none" ? 0 : h.keep === "active" ? Math.min(h.total, h.active) : h.total), 0);
    const active = rows.reduce((s, h) => s + (h.keep === "none" ? 0 : h.active), 0);
    const intervals = presenceIntervals(data, device);
    head.push(`${name(device)}: у лічильнику ${dur(counted)}` +
      (raw - counted >= 60 ? ` (не враховано ${dur(raw - counted)})` : "") +
      (active < counted * 0.8 ? `, з них з вводом ${dur(active)}` : "") +
      (intervals ? `; був за пристроєм ${intervals}` : ""));
  }
  if (head.length === 0) return "(за цей час даних немає)";
  return head.join("\n") + "\n\n" + (lines.length ? lines.join("\n") : "(подробиць немає)");
}

function markText(h: HourRow | undefined): string {
  if (!h?.keep) return "";
  return h.keep === "none" ? ` ✗ не враховано${h.reason ? ` (${h.reason})` : ""}` : ` ✗ враховано лише час з вводом${h.reason ? ` (${h.reason})` : ""}`;
}

function lowInput(h: HourRow): boolean {
  return h.total >= IDLE_MIN_HOUR_SECONDS && h.active < h.total * IDLE_MAX_ACTIVE_SHARE;
}

// Коли пристрій фіксував присутність: проміжки ≥ 5 хв, перерви до 10 хв склеєно
function presenceIntervals(data: DayData, device: string): string {
  const out: [number, number][] = [];
  for (let m = toMin(data.start), end = toMin(data.end); m < end; m++) {
    const local = fromMin(m);
    const bits = data.presence.get(`${device}|${local.slice(0, 10)}`);
    const minute = Number(local.slice(11, 13)) * 60 + Number(local.slice(14, 16));
    if (!bits || !(bits[minute >> 3] & (1 << (minute & 7)))) continue;
    const last = out.at(-1);
    if (last && m - last[1] <= 10) last[1] = m + 1;
    else out.push([m, m + 1]);
  }
  const long = out.filter(([s, e]) => e - s >= 5);
  if (long.length === 0) return "";
  return long.slice(0, 12).map(([s, e]) => span(s, e)).join(", ") + (long.length > 12 ? " …" : "");
}

// ===================== Підозріле =====================

// bed — коли він заснув після цього дня (відомо лише вранці наступного дня)
function findSuspicious(data: DayData, bed: string | null): string[] {
  const name = (id: string) => data.devices.get(id) ?? "?";
  const out: string[] = [];
  const groups = new Map<string, HourRow[]>();
  for (const h of data.hours) {
    if (h.keep) continue;
    const key = `${h.device}|${h.app}`;
    const list = groups.get(key) ?? [];
    list.push(h);
    groups.set(key, list);
  }
  for (const list of groups.values()) {
    list.sort((a, b) => a.slot.localeCompare(b.slot));
    // Години підряд, де лічильник набагато більший за ввід
    for (const run of runs(list.filter(lowInput))) {
      const total = run.reduce((s, h) => s + h.total, 0);
      if (total < IDLE_MIN_RUN_SECONDS) continue;
      const active = run.reduce((s, h) => s + h.active, 0);
      out.push(`- ${name(run[0].device)}: ${run[0].app} ${slotSpan(run)} — у лічильнику ${dur(total)}, а вводу лише ${dur(active)} ` +
        `(${Math.round(100 * active / total)} %). Відкрите без використання → keep="active"; відео чи читання — норма.`);
    }
    if (!bed) continue;
    // Безперервне використання, що тягнеться до засинання або вже після нього
    const bedMin = toMin(bed);
    for (const run of runs(list.filter((h) => h.total >= 5 * 60))) {
      const total = run.reduce((s, h) => s + h.total, 0);
      const runEnd = toMin(`${run.at(-1)!.slot}:00`) + 60;
      const runStart = toMin(`${run[0].slot}:00`);
      const after = run.filter((h) => toMin(`${h.slot}:00`) >= bedMin);
      if (after.length > 0) {
        out.push(`- ${name(run[0].device)}: ${run[0].app} ${slotSpan(after)} — ${dur(after.reduce((s, h) => s + h.total, 0))} ` +
          `уже після засинання (${bed.slice(11)}). Найімовірніше грало саме → keep="none".`);
      } else if (total >= BEFORE_SLEEP_MIN_RUN_SECONDS && runEnd >= bedMin - BEFORE_SLEEP_MINUTES && runStart < bedMin) {
        out.push(`- ${name(run[0].device)}: ${run[0].app} ${slotSpan(run)} — ${dur(total)} підряд упритул до засинання (${bed.slice(11)}). ` +
          `Якщо засинав під нього — останню годину keep="none".`);
      }
    }
  }
  return out;
}

function runs(list: HourRow[]): HourRow[][] {
  const out: HourRow[][] = [];
  for (const h of list) {
    const last = out.at(-1);
    if (last && toMin(`${h.slot}:00`) - toMin(`${last.at(-1)!.slot}:00`) === 60) last.push(h);
    else out.push([h]);
  }
  return out;
}

function slotSpan(run: HourRow[]): string {
  return `${run[0].slot.slice(5, 10).split("-").reverse().join(".")} ${run[0].slot.slice(11)}:00–${pad((Number(run.at(-1)!.slot.slice(11)) + 1) % 24)}:00`;
}

// Блок контексту для вечірнього підсумку: хронологія сьогодні + підозріле
export async function describeAudit(sql: Sql, tz: string, start: string, end: string, bed: string | null, title: string): Promise<string> {
  const data = await loadDay(sql, tz, start, end);
  const suspicious = findSuspicious(data, bed);
  return `## ${title}: хронологія по пристроях
${buildTimeline(data)}

## ${title}: підозріла статистика
${suspicious.length ? suspicious.join("\n") : "(нічого підозрілого код не знайшов; перевір хронологію сам)"}
`;
}

export async function hasSuspicious(sql: Sql, tz: string, start: string, end: string, bed: string | null): Promise<boolean> {
  return findSuspicious(await loadDay(sql, tz, start, end), bed).length > 0;
}

export const AUDIT_REVIEW_TASK =
  "\nПеред підсумком перевір статистику дня: розділи «хронологія» і «підозріла статистика». Якщо щось явно не було " +
  "реальним використанням (вікно просто лишилось відкритим без вводу; програма працювала, поки він спав чи засинав) — " +
  "виклич mark_invalid (keep=\"active\" — рахувати лише час з вводом; keep=\"none\" — не рахувати зовсім). Відео, фільм, " +
  "стрім, читання чи гра з геймпадом — це реальне використання навіть без вводу, їх не чіпай. Сумніваєшся — не позначай, " +
  "а коротко спитай у підсумку. Цифри в підсумку — вже без позначеного; що виправив — одним реченням. " +
  "Повну хронологію дня код надішле йому окремим повідомленням сам, у підсумку її не повторюй.";

export const AUDIT_PLAN_TASK =
  "\nЄ розділ «Учора перед сном»: перевір, чи не рахувалось учорашнє використання, поки він засинав чи спав, " +
  "або вікно без вводу. Явне — позначи через mark_invalid, у плані згадай це одним коротким реченням; сумнівне — не чіпай.";

// ===================== Інструменти =====================

export const auditTools: BetaTool[] = [
  {
    name: "mark_invalid",
    description: "Позначити години статистики як невалідні: програма була відкрита без використання або працювала, поки він спав. " +
      "Діє погодинно (години, що перетинають from–to). Його цифри, щоденник і довгострокова пам'ять перераховуються без цього.",
    input_schema: {
      type: "object",
      properties: {
        app: { type: "string", description: "Програма чи сайт так, як у хронології (напр. focustracker.app, YouTube)" },
        device: { type: "string", description: "Назва пристрою з хронології; без неї — усі пристрої" },
        from: { type: "string", description: "Початок, локальний час YYYY-MM-DDTHH:MM" },
        to: { type: "string", description: "Кінець, локальний час YYYY-MM-DDTHH:MM (не більше 24 год від from)" },
        keep: { type: "string", enum: ["active", "none"], description: "active — лишити лише час з вводом; none — не рахувати зовсім" },
        reason: { type: "string", description: "Коротко чому, напр. «відкрите без використання», «заснув під YouTube»" },
      },
      required: ["app", "from", "to", "keep", "reason"],
      additionalProperties: false,
    },
  },
  {
    name: "restore_valid",
    description: "Скасувати позначку mark_invalid (він каже, що справді користувався).",
    input_schema: {
      type: "object",
      properties: {
        app: { type: "string" },
        device: { type: "string", description: "Без неї — усі пристрої" },
        from: { type: "string", description: "YYYY-MM-DDTHH:MM" },
        to: { type: "string", description: "YYYY-MM-DDTHH:MM" },
      },
      required: ["app", "from", "to"],
      additionalProperties: false,
    },
  },
  {
    name: "day_timeline",
    description: "Повна хронологія дня по всіх пристроях (що в який час робив) і підозріла статистика. " +
      "Дата — день користувача (від пробудження), без неї — сьогодні.",
    input_schema: {
      type: "object",
      properties: { date: { type: "string", description: "YYYY-MM-DD" } },
      additionalProperties: false,
    },
  },
];

export async function executeAuditTool(
  sql: Sql, name: string, input: Record<string, unknown>, tz: string, nowLocal: string,
): Promise<string | null> {
  if (!auditTools.some((t) => t.name === name)) return null;
  await ensureAuditSchema(sql);

  if (name === "day_timeline") {
    const day = await userDay(sql, tz, 14);
    const date = /^\d{4}-\d{2}-\d{2}$/.test(String(input.date ?? "")) ? String(input.date) : day.day;
    const bounds = dayBounds(day.starts, date, nowLocal);
    if (!bounds) return `День ${date} не знайдено (відомі останні ~2 тижні).`;
    const bed = bounds.next ? day.beds.get(bounds.next) ?? null : null;
    return await describeAudit(sql, tz, bounds.start, bounds.end, bed, `День ${date}`);
  }

  const time = (v: unknown) => /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}$/.test(String(v)) ? String(v) : null;
  const from = time(input.from);
  const to = time(input.to);
  if (!from || !to || to <= from) throw new Error("Потрібні from < to у форматі YYYY-MM-DDTHH:MM.");
  if (toMin(to) - toMin(from) > MAX_MARK_HOURS * 60) throw new Error(`Не більше ${MAX_MARK_HOURS} год за раз.`);
  const app = String(input.app ?? "").trim();
  if (!app) throw new Error("Потрібна програма.");
  const device = String(input.device ?? "").trim();
  const firstSlot = from.slice(0, 13);
  const lastSlot = fromMin(toMin(to) - 1).slice(0, 13);

  if (name === "restore_valid") {
    const rows = await sql`
      delete from public.ft_usage_invalid i using public.ft_devices d
      where d.device_id = i.device_id and lower(i.app_name) = lower(${app})
        and (${device} = '' or d.name ilike ${"%" + device + "%"})
        and (i.date::text || 'T' || lpad(i.hour::text, 2, '0')) between ${firstSlot} and ${lastSlot}
      returning i.date`;
    if (rows.length === 0) return "Позначок за цей час не знайдено.";
    await recompute(sql, from, to);
    return `Повернуто ${rows.length} год статистики ${app}.`;
  }

  const keep = input.keep === "none" ? "none" : "active";
  const reason = String(input.reason ?? "").trim().slice(0, 120);
  const rows = await sql`
    insert into public.ft_usage_invalid (device_id, app_name, date, hour, keep, reason)
    select h.device_id, h.app_name, h.date, h.hour, ${keep}, ${reason}
    from public.ft_hourly_usage h join public.ft_devices d on d.device_id = h.device_id
    where lower(h.app_name) = lower(${app})
      and (${device} = '' or d.name ilike ${"%" + device + "%"})
      and (h.date::text || 'T' || lpad(h.hour::text, 2, '0')) between ${firstSlot} and ${lastSlot}
    on conflict (device_id, app_name, date, hour) do update
      set keep = excluded.keep, reason = excluded.reason, created_at = now()
    returning device_id, app_name, date, hour`;
  if (rows.length === 0) return `Статистики «${app}»${device ? ` на «${device}»` : ""} за ${from}–${to} немає. Перевір назву так, як у хронології.`;
  const [removed] = await sql`
    select coalesce(sum(case when ${keep} = 'none' then h.total_seconds
                             else greatest(h.total_seconds - h.active_seconds, 0) end), 0)::float8 as seconds
    from public.ft_hourly_usage h join public.ft_devices d on d.device_id = h.device_id
    where lower(h.app_name) = lower(${app})
      and (${device} = '' or d.name ilike ${"%" + device + "%"})
      and (h.date::text || 'T' || lpad(h.hour::text, 2, '0')) between ${firstSlot} and ${lastSlot}`;
  await recompute(sql, from, to);
  return `Позначено ${rows.length} год ${app}; не враховано ${dur(Number(removed.seconds))}.`;
}

// Цифри завершених днів (ft_coach_days) рахуються заново на наступному tick
async function recompute(sql: Sql, from: string, to: string) {
  await sql`delete from public.ft_coach_days where date between ${addDays(from.slice(0, 10), -1)}::date and ${to.slice(0, 10)}::date`;
  await sql`update public.ft_assistant_state set history_refreshed_at = null where id = 1`;
}

export function dayBounds(starts: Map<string, string>, date: string, nowLocal: string): { start: string; end: string; next: string | null } | null {
  const start = starts.get(date);
  if (!start) return null;
  const later = [...starts].filter(([, s]) => s > start).sort((a, b) => a[1].localeCompare(b[1]))[0];
  return { start, end: later ? later[1] : nowLocal, next: later ? later[0] : null };
}

// ===================== Час =====================

// Локальний «YYYY-MM-DDTHH:MM» ↔ хвилини (рахуємо як UTC: лише для арифметики)
function toMin(local: string): number {
  return Math.round(Date.parse(`${local.slice(0, 16)}:00Z`) / 60000);
}

function fromMin(minute: number): string {
  return new Date(minute * 60000).toISOString().slice(0, 16);
}

function span(start: number, end: number): string {
  return `${fromMin(start).slice(11)}–${fromMin(end).slice(11)}`;
}

function dur(seconds: number): string {
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) return `${minutes} хв`;
  return `${Math.floor(minutes / 60)} год ${minutes % 60} хв`;
}

function pad(n: number): string {
  return String(n).padStart(2, "0");
}
