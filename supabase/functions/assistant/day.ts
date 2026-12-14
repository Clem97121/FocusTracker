// День користувача починається, коли він прокинувся, а не опівночі й не о фіксованій годині.
// Він грає до 1–3 ночі й прокидається після обіду: нічна гра — це ще вчорашній день.
//
// Пробудження дня D: час пробудження зі слів користувача (ft_sleep, log_sleep), інакше — кінець сесії сну
// з Health Connect телефона (ft_health_sleep), інакше — кінець
// найдовшого сну за неактивністю на всіх пристроях (estimateSleep з body.ts, короткі нічні пробудження склеєні), якщо вона закінчилась уже
// в день D. Доки пробудження не видно (ще спить або ще не лягав), триває попередній день. Якщо сну не видно
// зовсім (не спав або немає даних) — новий день починається о FALLBACK_HOUR.
//
// Час тут — локальний рядок «YYYY-MM-DDTHH:MM»: такі рядки порівнюються як текст.

import type postgres from "npm:postgres@3.4.9";
import { addDays, estimateSleep, loadPhoneSleep } from "./body.ts";

type Sql = ReturnType<typeof postgres>;

export const FALLBACK_HOUR = 14;
// Перерва, що закінчилась раніше, — це не ранкове пробудження (напр. дрімав увечері до 00:30)
const MIN_WAKE_MINUTE = 4 * 60;

export interface UserDay {
  // Дата дня користувача (дата пробудження)
  day: string;
  // Початок поточного дня, локальний час
  start: string;
  // Звідки взято початок
  source: "logged" | "phone" | "estimated" | "fallback";
  // Початки останніх днів (дата → початок), щоб розкладати минулі дані по днях
  starts: Map<string, string>;
  // До якого дня користувача належить локальний момент (null — раніше за відомі дні)
  dayOf(local: string): string | null;
  // Коли ліг спати перед пробудженням дня (дата пробудження → локальний час), де це видно
  beds: Map<string, string>;
}

export async function userDay(sql: Sql, tz: string, history = 8, now = new Date()): Promise<UserDay> {
  const local = localParts(now, tz);
  const first = addDays(local.date, -history - 1);

  const bitmaps = await sql`
    select date::text as date, minutes from public.ft_activity
    where date between ${first}::date and ${local.date}::date`;
  const merged = new Map<string, Uint8Array>();
  for (const b of bitmaps) {
    const target = merged.get(b.date) ?? new Uint8Array(180);
    const bytes = b.minutes as Uint8Array;
    for (let i = 0; i < 180 && i < bytes.length; i++) target[i] |= bytes[i];
    merged.set(b.date, target);
  }
  const logged = new Map<string, { wake: string; bed: string }>();
  try {
    for (const r of await sql`
      select date::text as date, to_char(wake_at at time zone ${tz}, 'YYYY-MM-DD"T"HH24:MI') as wake,
             to_char(bed_at at time zone ${tz}, 'YYYY-MM-DD"T"HH24:MI') as bed
      from public.ft_sleep where date between ${first}::date and ${local.date}::date and wake_at <= now()`) {
      logged.set(r.date as string, { wake: r.wake as string, bed: r.bed as string });
    }
  } catch {
    // ft_sleep ще не створена — лише оцінка
  }

  const phone = await loadPhoneSleep(sql, tz, first, local.date);

  const wakeOf = (date: string): { at: string; bed: string; source: UserDay["source"] } | null => {
    const user = logged.get(date);
    if (user) return { at: user.wake, bed: user.bed, source: "logged" };
    const fromPhone = phone.get(date);
    if (fromPhone && fromPhone.wake >= `${date}T${clock(MIN_WAKE_MINUTE)}`) return { at: fromPhone.wake, bed: fromPhone.bed, source: "phone" };
    const sleep = estimateSleep(merged, date, { date: local.date, minute: local.minute });
    if (!sleep || sleep.end < 1440 + MIN_WAKE_MINUTE) return null;
    const bed = sleep.start < 1440 ? `${addDays(date, -1)}T${clock(sleep.start)}` : `${date}T${clock(sleep.start - 1440)}`;
    return { at: `${date}T${clock(sleep.end - 1440)}`, bed, source: "estimated" };
  };

  const starts = new Map<string, string>();
  const beds = new Map<string, string>();
  for (let i = history; i >= 1; i--) {
    const date = addDays(local.date, -i);
    const w = wakeOf(date);
    starts.set(date, w?.at ?? `${date}T${clock(FALLBACK_HOUR * 60)}`);
    if (w) beds.set(date, w.bed);
  }

  let day: string, start: string, source: UserDay["source"];
  const wake = wakeOf(local.date);
  if (wake) {
    ({ at: start, source } = wake);
    beds.set(local.date, wake.bed);
    day = local.date;
  } else if (local.minute >= FALLBACK_HOUR * 60) {
    day = local.date;
    start = `${local.date}T${clock(FALLBACK_HOUR * 60)}`;
    source = "fallback";
  } else {
    day = addDays(local.date, -1);
    start = starts.get(day)!;
    source = "fallback";
  }
  starts.set(day, start);
  if (day !== local.date) starts.delete(local.date);

  const ordered = [...starts].sort((a, b) => a[1].localeCompare(b[1]));
  const dayOf = (at: string): string | null => {
    let found: string | null = null;
    for (const [d, s] of ordered) if (s <= at) found = d;
    return found;
  };
  return { day, start, source, starts, dayOf, beds };
}

// Звичний час відходу до сну: медіана за днями, де сон видно (хвилини від 00:00 дня перед пробудженням,
// тож 01:30 ночі = 1530). null — замало даних.
export function typicalBedtime(day: UserDay, minSamples = 3): number | null {
  const minutes: number[] = [];
  for (const [wakeDate, bed] of day.beds) {
    const prev = addDays(wakeDate, -1);
    const m = Number(bed.slice(11, 13)) * 60 + Number(bed.slice(14, 16));
    const value = bed.slice(0, 10) === prev ? m : bed.slice(0, 10) === wakeDate ? 1440 + m : null;
    // Сон, що почався вдень (до 18:00 напередодні), — не нічний
    if (value !== null && value >= 18 * 60) minutes.push(value);
  }
  if (minutes.length < minSamples) return null;
  minutes.sort((a, b) => a - b);
  const mid = Math.floor(minutes.length / 2);
  return minutes.length % 2 ? minutes[mid] : Math.round((minutes[mid - 1] + minutes[mid]) / 2);
}

// Звичний час пробудження: медіана хвилин від 00:00 за днями, де пробудження видно (не fallback). null — замало даних.
export function typicalWake(day: UserDay, minSamples = 3): number | null {
  const minutes: number[] = [];
  for (const [date, start] of day.starts) {
    if (!day.beds.has(date) || start.slice(0, 10) !== date) continue;
    minutes.push(Number(start.slice(11, 13)) * 60 + Number(start.slice(14, 16)));
  }
  if (minutes.length < minSamples) return null;
  minutes.sort((a, b) => a - b);
  const mid = Math.floor(minutes.length / 2);
  return minutes.length % 2 ? minutes[mid] : Math.round((minutes[mid - 1] + minutes[mid]) / 2);
}

// Локальний момент «YYYY-MM-DDTHH:MM» за хвилинами від 00:00 дати (можуть бути ≥ 1440 і < 0)
export function localAt(date: string, minute: number): string {
  const shift = Math.floor(minute / 1440);
  return `${addDays(date, shift)}T${clock(minute - shift * 1440)}`;
}

// Локальна дата й хвилина від 00:00
export function localParts(date: Date, tz: string): { date: string; minute: number; iso: string } {
  const parts = Object.fromEntries(new Intl.DateTimeFormat("en-CA", {
    timeZone: tz, year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23",
  }).formatToParts(date).map((p) => [p.type, p.value]));
  const d = `${parts.year}-${parts.month}-${parts.day}`;
  return { date: d, minute: Number(parts.hour) * 60 + Number(parts.minute), iso: `${d}T${parts.hour}:${parts.minute}` };
}

function clock(minute: number): string {
  return `${String(Math.floor(minute / 60)).padStart(2, "0")}:${String(minute % 60).padStart(2, "0")}`;
}
