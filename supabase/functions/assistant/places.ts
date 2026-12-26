// Місця: де користувач був (вдома, на вулиці, в залі, в магазині). Вмикається на телефоні вручну.
//
// Телефон раз на 15 хвилин кладе одну точку в ft_location_points (координати округлені до ~10 м, точність у метрах).
// Маршрут не будуємо: кожну точку відносимо до найближчого названого місця (ft_places, їх називає користувач
// у чаті через name_place) або до «невідомого місця» (точки ближче 150 м одна до одної — те саме місце).
// Кожна точка «триває» до наступної, але не довше MAX_POINT_MINUTES — далі вважаємо, що даних немає.
// Сирі точки живуть KEEP_DAYS днів; назви місць — доки користувач їх не прибере.

import type postgres from "npm:postgres@3.4.9";
import type { BetaTool } from "npm:@anthropic-ai/sdk@0.128.0/resources/beta/messages/messages";

type Sql = ReturnType<typeof postgres>;

const KEEP_DAYS = 14;
const MAX_POINT_MINUTES = 45;
const UNKNOWN_RADIUS_M = 150;
const DEFAULT_RADIUS_M = 120;
const WEEK_DAYS = 7;
const KINDS = ["home", "work", "study", "gym", "shop", "food", "friends", "outdoors", "other"] as const;
const KIND_LABELS: Record<string, string> = {
  home: "дім", work: "робота", study: "навчання", gym: "спорт", shop: "магазин",
  food: "кафе/їжа", friends: "друзі/рідні", outdoors: "прогулянка/природа", other: "інше",
};

interface Point { at: Date; lat: number; lng: number; accuracy_m: number }
interface Place { id: number; name: string; kind: string; lat: number; lng: number; radius_m: number; address: string | null }
interface Segment { label: string; home: boolean; known: boolean; from: Date; to: Date; minutes: number }

let schemaReady = false;

export async function ensurePlacesSchema(sql: Sql) {
  if (schemaReady) return;
  await sql.unsafe(`
    create table if not exists public.ft_location_points (
      device_id uuid not null,
      at timestamptz not null,
      lat double precision not null,
      lng double precision not null,
      accuracy_m integer not null default 0,
      primary key (device_id, at)
    );
    create index if not exists ft_location_points_at on public.ft_location_points (at);
    create table if not exists public.ft_places (
      id bigserial primary key,
      name text not null unique,
      kind text not null default 'other',
      lat double precision not null,
      lng double precision not null,
      radius_m integer not null default ${DEFAULT_RADIUS_M},
      updated_at timestamptz not null default now()
    );
    alter table public.ft_places add column if not exists address text;
    alter table public.ft_location_points add column if not exists address text;
    alter table public.ft_location_points enable row level security;
    alter table public.ft_places enable row level security;
    do $$ begin
      if to_regprocedure('public.ft_is_owner()') is not null then
        revoke all on public.ft_location_points from anon;
        grant select, insert, update, delete on public.ft_location_points to authenticated;
        drop policy if exists ft_owner_all on public.ft_location_points;
        create policy ft_owner_all on public.ft_location_points for all to authenticated
          using (public.ft_is_owner()) with check (public.ft_is_owner());
        drop policy if exists ft_owner_read on public.ft_places;
        create policy ft_owner_read on public.ft_places for select to authenticated using (public.ft_is_owner());
      end if;
    end $$;`);
  schemaReady = true;
}

export async function cleanupPlaces(sql: Sql) {
  await ensurePlacesSchema(sql);
  await sql`delete from public.ft_location_points where at < now() - make_interval(days => ${KEEP_DAYS})`;
}

// ===================== Контекст =====================

// dayStart — початок дня користувача, локальний «YYYY-MM-DDTHH:MM» (day.ts)
export async function describePlaces(sql: Sql, tz: string, dayStart: string): Promise<string> {
  await ensurePlacesSchema(sql);
  const [any] = await sql`select 1 from public.ft_location_points where at > now() - interval '3 days' limit 1`;
  let places = await loadPlaces(sql);
  if (!any && places.length === 0) return "";
  // Місця, названі до появи адрес: беремо адресу найближчої точки телефона в межах місця (адресу визначає телефон)
  const missing = places.find((p) => !p.address);
  if (missing) {
    const [near] = await sql`
      select address from public.ft_location_points
      where address is not null and address <> ''
        and abs(lat - ${missing.lat}) < 0.002 and abs(lng - ${missing.lng}) < 0.003
      order by (lat - ${missing.lat})^2 + (lng - ${missing.lng})^2 limit 1`;
    if (near) await sql`update public.ft_places set address = ${near.address} where id = ${missing.id}`;
    places = await loadPlaces(sql);
  }

  const out = ["## Де він був (геолокація телефона раз на ~15 хв)"];
  out.push(places.length > 0
    ? "Відомі місця: " + places.map((p) => `${p.name} (${KIND_LABELS[p.kind] ?? p.kind}${p.address ? `, ${p.address}` : ""})`).join("; ") + "."
    : "Названих місць ще немає — дім, зал тощо треба назвати через name_place.");

  const time = formatter(tz);
  const today = await loadPoints(sql, { dayStart, tz });
  if (today.length === 0) {
    out.push("Сьогодні точок немає (телефон без геолокації, вимкнений чи без мережі).");
  } else {
    const segments = segment(today, places);
    const last = today[today.length - 1];
    out.push(`Сьогодні (останнє місце о ${time.format(last.at)}):`);
    for (const s of segments.slice(-20)) {
      out.push(`- ${time.format(s.from)}–${time.format(s.to)} ${s.label} (${hm(s.minutes)})`);
    }
    out.push(summary(segments));
  }

  // Останні дні за календарними днями — щоб бачити «третій день не виходив з дому»
  const week = await loadPoints(sql, { days: WEEK_DAYS });
  const date = new Intl.DateTimeFormat("en-CA", { timeZone: tz, year: "numeric", month: "2-digit", day: "2-digit" });
  const byDay = new Map<string, Point[]>();
  for (const p of week) {
    const d = date.format(p.at);
    byDay.set(d, [...(byDay.get(d) ?? []), p]);
  }
  const lines = [...byDay.entries()].slice(0, -1).map(([d, points]) => `- ${d.slice(8, 10)}.${d.slice(5, 7)}: ${summary(segment(points, places))}`);
  if (lines.length > 0) out.push("Попередні дні:", ...lines);
  return out.join("\n") + "\n";
}

function summary(segments: Segment[]): string {
  const total = new Map<string, number>();
  for (const s of segments) total.set(s.label, (total.get(s.label) ?? 0) + s.minutes);
  const hasHome = segments.some((s) => s.home);
  const away = segments.filter((s) => !s.home).reduce((t, s) => t + s.minutes, 0);
  const parts = [...total.entries()].sort((a, b) => b[1] - a[1]).map(([label, m]) => `${label} ${hm(m)}`);
  return (hasHome || away > 0 ? `поза домом ${hm(away)}; ` : "") + parts.join(", ");
}

// ===================== Розбір точок =====================

function segment(points: Point[], places: Place[]): Segment[] {
  const unknown: { lat: number; lng: number; label: string }[] = [];
  const segments: Segment[] = [];
  for (let i = 0; i < points.length; i++) {
    const p = points[i];
    const next = points[i + 1];
    const minutes = Math.min(MAX_POINT_MINUTES, next ? (next.at.getTime() - p.at.getTime()) / 60000 : 15);
    const end = new Date(p.at.getTime() + minutes * 60000);

    let label: string;
    let home = false;
    let known = false;
    const place = nearestPlace(p, places);
    if (place) {
      label = place.name;
      home = place.kind === "home";
      known = true;
    } else {
      let cluster = unknown.find((u) => distanceM(u, p) <= UNKNOWN_RADIUS_M);
      if (!cluster) {
        cluster = { lat: p.lat, lng: p.lng, label: `невідоме місце ${p.lat.toFixed(4)},${p.lng.toFixed(4)}` };
        unknown.push(cluster);
      }
      label = cluster.label;
    }

    const prev = segments[segments.length - 1];
    if (prev && prev.label === label && p.at.getTime() - prev.to.getTime() < 60000) {
      prev.to = end;
      prev.minutes += minutes;
    } else {
      segments.push({ label, home, known, from: p.at, to: end, minutes });
    }
  }
  return segments;
}

function nearestPlace(p: Point, places: Place[]): Place | null {
  let best: Place | null = null;
  let bestDistance = Infinity;
  for (const place of places) {
    const d = distanceM(place, p);
    // Погана точність розширює місце, але не безмежно
    if (d <= place.radius_m + Math.min(p.accuracy_m, 100) && d < bestDistance) {
      best = place;
      bestDistance = d;
    }
  }
  return best;
}

function distanceM(a: { lat: number; lng: number }, b: { lat: number; lng: number }): number {
  const rad = Math.PI / 180;
  const dLat = (b.lat - a.lat) * rad;
  const dLng = (b.lng - a.lng) * rad;
  const h = Math.sin(dLat / 2) ** 2 + Math.cos(a.lat * rad) * Math.cos(b.lat * rad) * Math.sin(dLng / 2) ** 2;
  return 2 * 6371000 * Math.asin(Math.sqrt(h));
}

async function loadPoints(sql: Sql, since: { dayStart: string; tz: string } | { days: number }): Promise<Point[]> {
  const rows = "days" in since
    ? await sql`
        select at, lat, lng, accuracy_m from public.ft_location_points
        where at >= now() - make_interval(days => ${since.days}) order by at`
    : await sql`
        select at, lat, lng, accuracy_m from public.ft_location_points
        where at >= (${since.dayStart}::timestamp at time zone ${since.tz}) order by at`;
  return rows.map((r) => ({ at: new Date(r.at), lat: Number(r.lat), lng: Number(r.lng), accuracy_m: Number(r.accuracy_m) }));
}

async function loadPlaces(sql: Sql): Promise<Place[]> {
  const rows = await sql`select id, name, kind, lat, lng, radius_m, address from public.ft_places order by name`;
  return rows.map((r) => ({
    id: Number(r.id), name: r.name, kind: r.kind, lat: Number(r.lat), lng: Number(r.lng), radius_m: Number(r.radius_m),
    address: r.address ?? null,
  }));
}

// ===================== Інструменти =====================

export const placeTools: BetaTool[] = [
  {
    name: "name_place",
    description: "Запам'ятати місце з геолокації телефона під назвою («Дім», «Зал», «АТБ біля дому»). Координати беруться " +
      "з точки телефона: поточної (за замовчуванням) або тієї, що була сьогодні о вказаному часі. Та сама назва — оновлює місце.",
    input_schema: {
      type: "object",
      properties: {
        name: { type: "string", description: "Назва місця словами користувача" },
        kind: { type: "string", enum: [...KINDS], description: "Тип місця; home — дім (від нього рахується «поза домом»)" },
        time: { type: "string", description: "Сьогоднішній час HH:MM, коли він там був (необов'язково, за замовчуванням зараз)" },
        radius_m: { type: "integer", description: "Радіус місця в метрах (необов'язково, 120 за замовчуванням; парк — більше)" },
      },
      required: ["name", "kind"],
      additionalProperties: false,
    },
  },
  {
    name: "where_am_i",
    description: "Приблизна адреса (вулиця, будинок, район, місто) за останньою точкою геолокації телефона — коли питає, " +
      "де він зараз, або яка адреса там, де він є. Точність ±десятки метрів, номер будинку може бути сусідній.",
    input_schema: { type: "object", properties: {}, additionalProperties: false },
  },
  {
    name: "forget_place",
    description: "Прибрати назване місце.",
    input_schema: {
      type: "object",
      properties: { name: { type: "string" } },
      required: ["name"],
      additionalProperties: false,
    },
  },
];

export async function executePlaceTool(
  sql: Sql, name: string, input: Record<string, unknown>, tz: string,
): Promise<string | null> {
  switch (name) {
    case "name_place": {
      await ensurePlacesSchema(sql);
      const placeName = String(input.name ?? "").trim();
      if (!placeName) throw new Error("Порожня назва місця");
      const kind = KINDS.includes(String(input.kind) as typeof KINDS[number]) ? String(input.kind) : "other";
      const radius = Math.min(1000, Math.max(30, Math.round(Number(input.radius_m) || DEFAULT_RADIUS_M)));
      const time = /^(\d{1,2}):(\d{2})$/.exec(String(input.time ?? "").trim());
      const [point] = time
        ? await sql`
            with t as (select ((now() at time zone ${tz})::date + ${`${time[1].padStart(2, "0")}:${time[2]}`}::time) at time zone ${tz} as at)
            select lat, lng, p.at, p.address from public.ft_location_points p, t
            where p.at between t.at - interval '40 minutes' and t.at + interval '40 minutes'
            order by abs(extract(epoch from p.at - t.at)) limit 1`
        : await sql`
            select lat, lng, at, address from public.ft_location_points
            where at > now() - interval '60 minutes' order by at desc limit 1`;
      if (!point) {
        return time
          ? "Немає точки телефона близько до цього часу — місце не записано."
          : "Немає свіжої точки телефона (за останню годину) — місце не записано. Хай відкриє FocusTracker на телефоні й натисне «Синхронізувати», потім спробуй ще раз.";
      }
      const address = point.address || await reverseGeocode(Number(point.lat), Number(point.lng));
      await sql`
        insert into public.ft_places (name, kind, lat, lng, radius_m, address)
        values (${placeName}, ${kind}, ${point.lat}, ${point.lng}, ${radius}, ${address ?? ""})
        on conflict (name) do update set kind = excluded.kind, lat = excluded.lat, lng = excluded.lng,
          radius_m = excluded.radius_m, address = excluded.address, updated_at = now()`;
      return `Місце «${placeName}» записано${address ? `, приблизна адреса: ${address}` : ""}.`;
    }
    case "where_am_i": {
      await ensurePlacesSchema(sql);
      const [point] = await sql`select lat, lng, at, address from public.ft_location_points order by at desc limit 1`;
      if (!point) return "Точок геолокації телефона немає.";
      const address = point.address || await reverseGeocode(Number(point.lat), Number(point.lng));
      const at = formatter(tz).format(new Date(point.at));
      return address
        ? `Остання точка телефона о ${at}: приблизно ${address}.`
        : `Остання точка о ${at}: ${Number(point.lat).toFixed(4)},${Number(point.lng).toFixed(4)}; адресу визначити не вдалося (${lastGeocodeError}). Адресу визначає телефон — можливо, на ньому ще стара версія FocusTracker без цього, хай оновить.`;
    }
    case "forget_place": {
      await ensurePlacesSchema(sql);
      const rows = await sql`delete from public.ft_places where name = ${String(input.name ?? "").trim()} returning id`;
      return rows.length > 0 ? "Місце прибрано." : "Такого місця немає.";
    }
    default:
      return null;
  }
}

// ===================== Допоміжне =====================

function formatter(tz: string) {
  return new Intl.DateTimeFormat("uk-UA", { timeZone: tz, hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
}

function hm(minutes: number): string {
  const m = Math.round(minutes);
  return m >= 60 ? `${Math.floor(m / 60)} год ${m % 60} хв` : `${m} хв`;
}

// Адреса за координатами (дані OpenStreetMap, безкоштовно, без ключа). Спершу Photon (komoot),
// бо Nominatim часто відмовляє хмарним серверам; Nominatim — запасний.
// Повертає «вулиця будинок, район, місто» або null; причину збою пише в lastGeocodeError.
export let lastGeocodeError = "";

async function reverseGeocode(lat: number, lng: number): Promise<string | null> {
  const errors: string[] = [];
  for (const provider of [photon, nominatim]) {
    try {
      const address = await provider(lat, lng);
      if (address) return address;
      errors.push(`${provider.name}: адреси немає`);
    } catch (e) {
      errors.push(`${provider.name}: ${e instanceof Error ? e.message : e}`);
    }
  }
  lastGeocodeError = errors.join("; ");
  console.error(`reverseGeocode ${lastGeocodeError}`);
  return null;
}

// deno-lint-ignore no-explicit-any
async function getJson(url: string): Promise<any> {
  const response = await fetch(url, {
    headers: { "user-agent": "FocusTracker-coach/1.0", accept: "application/json" },
    signal: AbortSignal.timeout(8_000),
  });
  if (!response.ok) throw new Error(`HTTP ${response.status} ${(await response.text()).slice(0, 120)}`);
  return await response.json();
}

function join(street: unknown, house: unknown, district: unknown, city: unknown): string | null {
  const parts = [[street, house].filter(Boolean).join(" "), district, city].filter(Boolean);
  return parts.length ? parts.join(", ") : null;
}

async function photon(lat: number, lng: number): Promise<string | null> {
  const body = await getJson(`https://photon.komoot.io/reverse?lat=${lat}&lon=${lng}&limit=1`);
  const p = body.features?.[0]?.properties;
  if (!p) return null;
  return join(p.street ?? (p.housenumber ? null : p.name), p.housenumber, p.district ?? p.locality, p.city ?? p.town ?? p.village);
}

async function nominatim(lat: number, lng: number): Promise<string | null> {
  const body = await getJson(
    `https://nominatim.openstreetmap.org/reverse?format=jsonv2&zoom=18&addressdetails=1&accept-language=uk&lat=${lat}&lon=${lng}`,
  );
  const a = body.address ?? {};
  return join(a.road ?? a.pedestrian ?? a.footway, a.house_number, a.suburb ?? a.city_district ?? a.quarter ?? a.neighbourhood,
    a.city ?? a.town ?? a.village);
}
