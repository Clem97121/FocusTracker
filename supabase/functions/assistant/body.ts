// Тіло користувача: сон і їжа. Ще одне джерело даних для Коуча — таблиці + інструменти + опис у контексті.
//
// Сон: якщо телефон передав сесію сну з Health Connect (її пише інша програма, напр. Samsung Health) —
//   беремо її. Інакше оцінюємо сам — найдовша перерва без активності на всіх пристроях (ft_activity, хвилини присутності
//   ПК і телефона) у вікні з 18:00 попереднього дня до 18:00 дня пробудження. Якщо користувач сам сказав,
//   коли спав, — запис у ft_sleep (log_sleep) важливіший за все інше.
// Кроки: телефон сам рахує їх датчиком і кладе в Health Connect; застосунок на телефоні передає суму
//   за кожен день у ft_health_steps (ft_health_sleep — сесії сну). Обидві таблиці пише телефон, тож їм потрібен запис.
// Їжа: користувач пише чи фотографує їжу в чат, Коуч записує її через log_meal у ft_meals.
// Фото з чату телефона лежить у ft_assistant_messages.image (base64 JPEG) і потрапляє до моделі як зображення.

import type postgres from "npm:postgres@3.4.9";
import type { BetaTool } from "npm:@anthropic-ai/sdk@0.128.0/resources/beta/messages/messages";

type Sql = ReturnType<typeof postgres>;

const NIGHTS_IN_CONTEXT = 7;
const MIN_SLEEP_MINUTES = 180;
// Вікно пошуку сну: з 18:00 попереднього дня до 18:00 дня пробудження
const WINDOW_START_MINUTE = 18 * 60;

let schemaReady = false;

export async function ensureBodySchema(sql: Sql) {
  if (schemaReady) return;
  await sql.unsafe(`
    create table if not exists public.ft_sleep (
      date date primary key,
      bed_at timestamptz not null,
      wake_at timestamptz not null,
      quality smallint check (quality between 1 and 5),
      note text not null default '',
      updated_at timestamptz not null default now()
    );
    create table if not exists public.ft_meals (
      id bigserial primary key,
      at timestamptz not null,
      description text not null,
      kcal integer,
      protein_g integer,
      from_photo boolean not null default false,
      created_at timestamptz not null default now()
    );
    create index if not exists ft_meals_at on public.ft_meals (at);
    create table if not exists public.ft_health_steps (
      device_id uuid not null,
      date date not null,
      steps integer not null,
      updated_at timestamptz not null default now(),
      primary key (device_id, date)
    );
    create table if not exists public.ft_health_sleep (
      device_id uuid not null,
      start_at timestamptz not null,
      end_at timestamptz not null,
      asleep_minutes integer,
      source text not null default '',
      title text,
      updated_at timestamptz not null default now(),
      primary key (device_id, start_at)
    );
    create table if not exists public.ft_sleep_nights (
      date date primary key,
      minutes integer not null,
      bed text not null default '',
      wake text not null default '',
      source text not null default '',
      updated_at timestamptz not null default now()
    );
    alter table public.ft_sleep_nights enable row level security;
    alter table public.ft_health_steps enable row level security;
    alter table public.ft_health_sleep enable row level security;
    alter table public.ft_sleep enable row level security;
    alter table public.ft_meals enable row level security;
    alter table public.ft_assistant_messages add column if not exists image text;
    do $$ begin
      if to_regprocedure('public.ft_is_owner()') is not null then
        drop policy if exists ft_owner_read on public.ft_sleep;
        create policy ft_owner_read on public.ft_sleep for select to authenticated using (public.ft_is_owner());
        drop policy if exists ft_owner_read on public.ft_sleep_nights;
        create policy ft_owner_read on public.ft_sleep_nights for select to authenticated using (public.ft_is_owner());
        drop policy if exists ft_owner_read on public.ft_meals;
        create policy ft_owner_read on public.ft_meals for select to authenticated using (public.ft_is_owner());
        revoke all on public.ft_health_steps, public.ft_health_sleep from anon;
        grant select, insert, update, delete on public.ft_health_steps, public.ft_health_sleep to authenticated;
        drop policy if exists ft_owner_all on public.ft_health_steps;
        create policy ft_owner_all on public.ft_health_steps for all to authenticated
          using (public.ft_is_owner()) with check (public.ft_is_owner());
        drop policy if exists ft_owner_all on public.ft_health_sleep;
        create policy ft_owner_all on public.ft_health_sleep for all to authenticated
          using (public.ft_is_owner()) with check (public.ft_is_owner());
      end if;
    end $$;`);
  schemaReady = true;
}

// ===================== Контекст =====================

// dayOf — до якого дня користувача належить локальний момент «YYYY-MM-DDTHH:MM» (див. day.ts)
export async function describeBody(
  sql: Sql, tz: string, today: string, dayOf: (local: string) => string | null,
): Promise<string> {
  await ensureBodySchema(sql);
  return `## Сон (останні ночі; дата — день пробудження)
${await describeSleep(sql, tz, today)}
## Кроки (телефон рахує сам, за календарними днями)
${await describeSteps(sql, tz, localNow(tz).date)}
## Їжа сьогодні
${await describeMeals(sql, tz, today, dayOf)}`;
}

async function describeSleep(sql: Sql, tz: string, today: string): Promise<string> {
  const first = addDays(today, -NIGHTS_IN_CONTEXT);
  const bitmaps = await sql`
    select date::text as date, minutes from public.ft_activity
    where date between ${first}::date and ${today}::date`;
  const merged = new Map<string, Uint8Array>();
  for (const b of bitmaps) {
    const target = merged.get(b.date) ?? new Uint8Array(180);
    const bytes = b.minutes as Uint8Array;
    for (let i = 0; i < 180 && i < bytes.length; i++) target[i] |= bytes[i];
    merged.set(b.date, target);
  }

  const logged = await sql`
    select date::text as date,
           to_char(bed_at at time zone ${tz}, 'HH24:MI') as bed, to_char(wake_at at time zone ${tz}, 'HH24:MI') as wake,
           extract(epoch from wake_at - bed_at)::int as seconds, quality, note
    from public.ft_sleep where date > ${first}::date and date <= ${today}::date`;
  const byDate = new Map(logged.map((r) => [r.date as string, r]));

  const phone = await loadPhoneSleep(sql, tz, first, today);

  const now = localNow(tz);
  const lines: string[] = [];
  for (let i = NIGHTS_IN_CONTEXT - 1; i >= 0; i--) {
    const date = addDays(today, -i);
    const label = `${date.slice(8, 10)}.${date.slice(5, 7)}`;
    const user = byDate.get(date);
    if (user) {
      const extra = [user.quality ? `якість ${user.quality}/5` : "", user.note].filter(Boolean).join(", ");
      lines.push(`- ${label}: ${user.bed}–${user.wake} (${hm(Number(user.seconds) / 60)}), зі слів користувача${extra ? "; " + extra : ""}`);
      continue;
    }
    const fromPhone = phone.get(date);
    if (fromPhone) {
      const asleep = fromPhone.asleep !== null ? `, з них спав ${hm(fromPhone.asleep)}` : "";
      lines.push(`- ${label}: ${fromPhone.bed.slice(11)}–${fromPhone.wake.slice(11)} (${hm(fromPhone.minutes)}${asleep}), з телефона (${fromPhone.source || "Health Connect"})`);
      continue;
    }
    const sleep = estimateSleep(merged, date, now);
    lines.push(sleep
      ? `- ${label}: ~${clock(sleep.start)}–${clock(sleep.end)} (${hm(sleep.minutes)}), оцінка за неактивністю пристроїв`
      : `- ${label}: невідомо`);
  }
  return lines.join("\n") + "\n(Оцінка — перерви, коли не торкався ні ПК, ні телефона; короткі нічні пробудження (глянув телефон і заснув знову) склеєні в один сон, їхні хвилини не враховані. Могла бути й прогулянка без телефона.)\n";
}

// Сон останніх ночей для сторінки статистики (ft_sleep_nights): щотику, тож минула ніч з'являється
// одразу після пробудження, а не лише ввечері, коли рахується підсумок дня (ft_coach_days).
// Пріоритет той самий, що в контексті Коуча: зі слів користувача > Health Connect > оцінка за неактивністю.
const NIGHTS_TO_REFRESH = 3;

export async function refreshSleepNights(sql: Sql, tz: string) {
  await ensureBodySchema(sql);
  const now = localNow(tz);
  const last = now.date;
  const first = addDays(last, -(NIGHTS_TO_REFRESH - 1));

  const bitmaps = await sql`
    select date::text as date, minutes from public.ft_activity
    where date between ${addDays(first, -1)}::date and ${last}::date`;
  const merged = new Map<string, Uint8Array>();
  for (const b of bitmaps) {
    const target = merged.get(b.date) ?? new Uint8Array(180);
    const bytes = b.minutes as Uint8Array;
    for (let i = 0; i < 180 && i < bytes.length; i++) target[i] |= bytes[i];
    merged.set(b.date, target);
  }
  const logged = await sql`
    select date::text as date,
           to_char(bed_at at time zone ${tz}, 'HH24:MI') as bed, to_char(wake_at at time zone ${tz}, 'HH24:MI') as wake,
           (extract(epoch from wake_at - bed_at) / 60)::int as minutes
    from public.ft_sleep where date between ${first}::date and ${last}::date`;
  const byDate = new Map(logged.map((r) => [r.date as string, r]));
  const phone = await loadPhoneSleep(sql, tz, first, last);

  for (let date = first; date <= last; date = addDays(date, 1)) {
    let night: { minutes: number; bed: string; wake: string; source: string } | null = null;
    const user = byDate.get(date);
    const fromPhone = phone.get(date);
    if (user && Number(user.minutes) > 0) {
      night = { minutes: Number(user.minutes), bed: user.bed as string, wake: user.wake as string, source: "user" };
    } else if (fromPhone) {
      night = { minutes: fromPhone.asleep ?? fromPhone.minutes, bed: fromPhone.bed.slice(11), wake: fromPhone.wake.slice(11), source: "phone" };
    } else {
      const sleep = estimateSleep(merged, date, now);
      if (sleep) night = { minutes: sleep.minutes, bed: clock(sleep.start), wake: clock(sleep.end), source: "estimate" };
    }
    if (!night) {
      // Оцінка могла зникнути (напр. ще спить) — старий рядок не лишаємо
      await sql`delete from public.ft_sleep_nights where date = ${date}::date`;
      continue;
    }
    await sql`
      insert into public.ft_sleep_nights (date, minutes, bed, wake, source, updated_at)
      values (${date}::date, ${night.minutes}, ${night.bed}, ${night.wake}, ${night.source}, now())
      on conflict (date) do update set minutes = excluded.minutes, bed = excluded.bed, wake = excluded.wake,
        source = excluded.source, updated_at = now()`;
  }
}

export interface PhoneSleep {
  // Локальний час «YYYY-MM-DDTHH:MM»
  bed: string;
  wake: string;
  minutes: number;
  asleep: number | null;
  source: string;
}

// Сесії сну з Health Connect (ft_health_sleep): дата пробудження → найдовша сесія, що закінчилась у цей день
// (коротші — денна дрімота). Таблиці ще може не бути — тоді порожньо.
export async function loadPhoneSleep(sql: Sql, tz: string, first: string, last: string): Promise<Map<string, PhoneSleep>> {
  const result = new Map<string, PhoneSleep>();
  try {
    const rows = await sql`
      select to_char(start_at at time zone ${tz}, 'YYYY-MM-DD"T"HH24:MI') as bed,
             to_char(end_at at time zone ${tz}, 'YYYY-MM-DD"T"HH24:MI') as wake,
             (extract(epoch from end_at - start_at) / 60)::int as minutes, asleep_minutes, source
      from public.ft_health_sleep
      where (end_at at time zone ${tz})::date between ${first}::date and ${last}::date and end_at <= now()
        and end_at - start_at >= interval '2 hours'
      order by end_at - start_at desc`;
    for (const r of rows) {
      const date = (r.wake as string).slice(0, 10);
      if (result.has(date)) continue;
      result.set(date, {
        bed: r.bed as string, wake: r.wake as string, minutes: Number(r.minutes),
        asleep: r.asleep_minutes === null ? null : Number(r.asleep_minutes), source: sourceName(r.source as string),
      });
    }
  } catch {
    // ft_health_sleep ще не створена
  }
  return result;
}

function sourceName(pkg: string): string {
  const known: Record<string, string> = {
    "com.sec.android.app.shealth": "Samsung Health",
    "com.google.android.apps.fitness": "Google Fit",
    "com.urbandroid.sleep": "Sleep as Android",
    "com.google.android.apps.wellbeing": "Режим сну",
  };
  return known[pkg] ?? pkg;
}

async function describeSteps(sql: Sql, tz: string, today: string): Promise<string> {
  let rows: Record<string, unknown>[] = [];
  try {
    // Кілька телефонів — беремо більший підрахунок за день, а не суму (той самий день не ходять двічі)
    rows = await sql`
      select date::text as date, max(steps)::int as steps, max(updated_at) as updated_at
      from public.ft_health_steps where date between ${addDays(today, -6)}::date and ${today}::date
      group by date order by date`;
  } catch {
    // таблиці ще немає
  }
  if (rows.length === 0) return "(немає даних: на телефоні не дано доступ до кроків у Health Connect)\n";
  const byDate = new Map(rows.map((r) => [r.date as string, Number(r.steps)]));
  const lines = [];
  for (let i = 6; i >= 0; i--) {
    const date = addDays(today, -i);
    const steps = byDate.get(date);
    lines.push(`${date.slice(8, 10)}.${date.slice(5, 7)}: ${steps === undefined ? "—" : steps.toLocaleString("uk-UA")}`);
  }
  const last = rows.find((r) => r.date === today)?.updated_at as Date | undefined;
  const asOf = last ? ` (сьогодні — станом на ${new Intl.DateTimeFormat("uk-UA", { timeZone: tz, hour: "2-digit", minute: "2-digit" }).format(last)})` : "";
  return lines.join("; ") + asOf + "\n";
}

// Сон за неактивністю: перерви без активності у вікні, склеєні через короткі пробудження
// (глянув телефон уночі й заснув знову). Хвилини рахуються від 00:00 попереднього календарного дня;
// minutes — сон без хвилин пробуджень. null — даних немає, сон коротший за 3 год або ще триває.
const MIN_GAP_MINUTES = 45;          // коротші перерви — це просто пауза, а не сон
const MAX_WAKE_ACTIVE_MINUTES = 40;  // стільки активних хвилин між двома перервами ще вважаються пробудженням
const MAX_WAKE_SPAN_MINUTES = 90;    // і не довше, ніж стільки від кінця однієї перерви до початку наступної

export function estimateSleep(
  merged: Map<string, Uint8Array>, wakeDate: string, now: { date: string; minute: number },
): { start: number; end: number; minutes: number } | null {
  const prev = merged.get(addDays(wakeDate, -1));
  const day = merged.get(wakeDate);
  if (!prev && !day) return null;

  const active = (m: number) => {
    const bitmap = m < 1440 ? prev : day;
    const i = m % 1440;
    return bitmap ? (bitmap[i >> 3] & (1 << (i & 7))) !== 0 : false;
  };
  const from = WINDOW_START_MINUTE;
  let to = 1440 + WINDOW_START_MINUTE;
  if (now.date === wakeDate) to = Math.min(to, 1440 + now.minute);
  else if (now.date === addDays(wakeDate, -1)) to = Math.min(to, now.minute);
  else if (now.date < wakeDate) return null;

  // Завершені перерви (перерва, що триває досі, не рахується: пробудження ще не було)
  const gaps: { start: number; end: number }[] = [];
  let gapStart = -1;
  for (let m = from; m < to; m++) {
    if (!active(m)) {
      if (gapStart < 0) gapStart = m;
      continue;
    }
    if (gapStart >= 0 && m - gapStart >= MIN_GAP_MINUTES) gaps.push({ start: gapStart, end: m });
    gapStart = -1;
  }

  const activeBetween = (a: number, b: number) => {
    let n = 0;
    for (let m = a; m < b; m++) if (active(m)) n++;
    return n;
  };

  let best: { start: number; end: number; minutes: number } | null = null;
  let current: { start: number; end: number; awake: number } | null = null;
  const close = () => {
    if (!current) return;
    const minutes = current.end - current.start - current.awake;
    if (minutes >= MIN_SLEEP_MINUTES && (!best || minutes > best.minutes)) {
      best = { start: current.start, end: current.end, minutes };
    }
  };
  for (const gap of gaps) {
    if (current && gap.start - current.end <= MAX_WAKE_SPAN_MINUTES
        && activeBetween(current.end, gap.start) <= MAX_WAKE_ACTIVE_MINUTES) {
      current.awake += activeBetween(current.end, gap.start);
      current.end = gap.end;
      continue;
    }
    close();
    current = { start: gap.start, end: gap.end, awake: 0 };
  }
  close();
  return best;
}

async function describeMeals(
  sql: Sql, tz: string, today: string, dayOf: (local: string) => string | null,
): Promise<string> {
  // Їжа після півночі до сну — ще вчорашній день (день починається з пробудження)
  const rows = (await sql`
    select id, to_char(at at time zone ${tz}, 'HH24:MI') as time, description, kcal, protein_g, from_photo,
           to_char(at at time zone ${tz}, 'YYYY-MM-DD"T"HH24:MI') as local
    from public.ft_meals
    where (at at time zone ${tz})::date between ${addDays(today, -4)}::date and ${addDays(today, 1)}::date
    order by at`).map((r) => ({ ...r, day: dayOf(r.local as string) }) as Record<string, unknown>);
  const todayRows = rows.filter((r) => r.day === today);
  const lines = todayRows.map((r) =>
    `- #${r.id} ${r.time} ${r.description}${r.kcal ? `, ~${r.kcal} ккал` : ""}${r.protein_g ? `, білок ~${r.protein_g} г` : ""}${r.from_photo ? " (з фото)" : ""}`);
  if (lines.length === 0) lines.push("(нічого не записано)");
  else lines.push(`Разом: ~${sum(todayRows, "kcal")} ккал, білок ~${sum(todayRows, "protein_g")} г (оцінка)`);

  const past = [1, 2, 3].map((i) => addDays(today, -i)).map((d) => {
    const list = rows.filter((r) => r.day === d);
    return `${d.slice(8, 10)}.${d.slice(5, 7)}: ${list.length === 0 ? "не записано" : `${list.length} прийоми, ~${sum(list, "kcal")} ккал`}`;
  });
  lines.push(`Попередні дні: ${past.join("; ")}`);
  return lines.join("\n") + "\n";
}

// ===================== Інструменти =====================

export const bodyTools: BetaTool[] = [
  {
    name: "log_meal",
    description: "Записати, що користувач з'їв (зі слів або з фото в чаті). Калорії й білок оціни сам, приблизно.",
    input_schema: {
      type: "object",
      properties: {
        description: { type: "string", description: "Що саме й скільки, коротко: «гречка з куркою, велика тарілка»" },
        time: { type: "string", description: "Коли їв, HH:MM за його часом (необов'язково, за замовчуванням зараз)" },
        kcal: { type: "integer", description: "Приблизна калорійність" },
        protein_g: { type: "integer", description: "Приблизно білка, г" },
        from_photo: { type: "boolean", description: "true, якщо визначив за фото" },
      },
      required: ["description"],
      additionalProperties: false,
    },
  },
  {
    name: "delete_meal",
    description: "Видалити помилковий запис їжі за номером (#id з розділу «Їжа сьогодні»).",
    input_schema: {
      type: "object",
      properties: { id: { type: "integer" } },
      required: ["id"],
      additionalProperties: false,
    },
  },
  {
    name: "log_sleep",
    description: "Записати сон зі слів користувача (точніше за оцінку). Дата — день пробудження.",
    input_schema: {
      type: "object",
      properties: {
        date: { type: "string", description: "День пробудження, YYYY-MM-DD (необов'язково, за замовчуванням сьогодні)" },
        bedtime: { type: "string", description: "Коли заснув, HH:MM" },
        wake: { type: "string", description: "Коли прокинувся, HH:MM" },
        quality: { type: "integer", description: "Як виспався, 1–5 (необов'язково)" },
        note: { type: "string", description: "Коротка примітка (необов'язково): «прокидався», «снодійне»" },
      },
      required: ["bedtime", "wake"],
      additionalProperties: false,
    },
  },
];

export async function executeBodyTool(
  sql: Sql, name: string, input: Record<string, unknown>, tz: string, today: string,
): Promise<string | null> {
  switch (name) {
    case "log_meal": {
      await ensureBodySchema(sql);
      const description = String(input.description ?? "").trim();
      if (!description) throw new Error("Порожній опис їжі");
      const time = hhmm(input.time);
      const photo = input.from_photo === true;
      // Час без дати: сьогодні за його годинником, а якщо це ще не настало — вчора
      const [row] = time
        ? await sql`
            with t as (select ((now() at time zone ${tz})::date + ${time}::time) at time zone ${tz} as at)
            insert into public.ft_meals (at, description, kcal, protein_g, from_photo)
            select case when at > now() then at - interval '1 day' else at end,
                   ${description}, ${int(input.kcal)}, ${int(input.protein_g)}, ${photo} from t
            returning id`
        : await sql`
            insert into public.ft_meals (at, description, kcal, protein_g, from_photo)
            values (now(), ${description}, ${int(input.kcal)}, ${int(input.protein_g)}, ${photo})
            returning id`;
      return `Записано (#${row.id}).`;
    }
    case "delete_meal": {
      await ensureBodySchema(sql);
      const rows = await sql`delete from public.ft_meals where id = ${int(input.id) ?? -1} returning id`;
      return rows.length > 0 ? "Видалено." : "Такого запису немає.";
    }
    case "log_sleep": {
      await ensureBodySchema(sql);
      const bed = hhmm(input.bedtime);
      const wake = hhmm(input.wake);
      if (!bed || !wake) throw new Error("Потрібні bedtime і wake у форматі HH:MM");
      const date = /^\d{4}-\d{2}-\d{2}$/.test(String(input.date ?? "")) ? String(input.date) : today;
      // Ліг після обіду (15:00 і пізніше) — це ще попередній календарний день
      const bedDate = Number(bed.slice(0, 2)) >= 15 ? addDays(date, -1) : date;
      const quality = int(input.quality);
      await sql`
        insert into public.ft_sleep (date, bed_at, wake_at, quality, note)
        values (${date}::date, (${bedDate}::date + ${bed}::time) at time zone ${tz},
                (${date}::date + ${wake}::time) at time zone ${tz},
                ${quality && quality >= 1 && quality <= 5 ? quality : null}, ${String(input.note ?? "").trim()})
        on conflict (date) do update set bed_at = excluded.bed_at, wake_at = excluded.wake_at,
          quality = excluded.quality, note = excluded.note, updated_at = now()`;
      return "Сон записано.";
    }
    default:
      return null;
  }
}

// ===================== Допоміжне =====================

function localNow(tz: string): { date: string; minute: number } {
  const parts = Object.fromEntries(new Intl.DateTimeFormat("en-CA", {
    timeZone: tz, year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23",
  }).formatToParts(new Date()).map((p) => [p.type, p.value]));
  return { date: `${parts.year}-${parts.month}-${parts.day}`, minute: Number(parts.hour) * 60 + Number(parts.minute) };
}

export function addDays(date: string, days: number): string {
  const t = new Date(`${date}T00:00:00Z`);
  t.setUTCDate(t.getUTCDate() + days);
  return t.toISOString().slice(0, 10);
}

function clock(minute: number): string {
  const m = minute % 1440;
  return `${String(Math.floor(m / 60)).padStart(2, "0")}:${String(m % 60).padStart(2, "0")}`;
}

function hm(minutes: number): string {
  const m = Math.round(minutes);
  return `${Math.floor(m / 60)} год ${m % 60} хв`;
}

function hhmm(value: unknown): string | null {
  const match = /^(\d{1,2}):(\d{2})$/.exec(String(value ?? "").trim());
  if (!match || Number(match[1]) > 23 || Number(match[2]) > 59) return null;
  return `${match[1].padStart(2, "0")}:${match[2]}`;
}

function int(value: unknown): number | null {
  const n = Math.round(Number(value));
  return Number.isFinite(n) && value !== null && value !== undefined && value !== "" ? n : null;
}

function sum(rows: Record<string, unknown>[], key: string): number {
  return rows.reduce((total, r) => total + (Number(r[key]) || 0), 0);
}
