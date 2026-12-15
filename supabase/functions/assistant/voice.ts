// Голос з мікрофона ПК (вмикається в налаштуваннях ПК, за замовчуванням вимкнено).
// ПК розпізнає мову сам (Whisper) і надсилає лише текст. Звертання «Коуч, …» приходять звичайними
// повідомленнями чату з позначкою 🎤; у режимі «усе» решта почутого лягає в ft_voice_heard —
// її Коуч бачить як контекст (остання година), відповідати на кожну фразу не треба. Текст живе 7 днів.

import type postgres from "npm:postgres@3.4.9";

type Sql = ReturnType<typeof postgres>;

const KEEP_DAYS = 7;
const RECENT_MINUTES = 60;
const MAX_LINES = 60;

export async function ensureVoiceSchema(sql: Sql) {
  await sql`
    create table if not exists public.ft_voice_heard (
      id bigserial primary key,
      device_id uuid not null,
      heard_at timestamptz not null default now(),
      text text not null
    )`;
  await sql`delete from public.ft_voice_heard where heard_at < now() - make_interval(days => ${KEEP_DAYS})`;
}

// Блок контексту: що він казав уголос за останню годину
export async function describeVoiceRecent(sql: Sql, tz: string, names: Map<string, string>): Promise<string> {
  const rows = await sql`
    select device_id::text as device_id, heard_at, text from public.ft_voice_heard
    where heard_at > now() - make_interval(mins => ${RECENT_MINUTES})
    order by heard_at desc limit ${MAX_LINES}`;
  if (rows.length === 0) return "";
  const time = new Intl.DateTimeFormat("uk-UA", { timeZone: tz, hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  return "## Що він казав уголос (мікрофон ПК, остання година; розпізнано автоматично, можливі помилки, " +
    "звук з відео й дзвінків теж сюди потрапляє)\n" +
    rows.reverse().map((r) => `${time.format(new Date(r.heard_at))} ${names.get(r.device_id) ?? "?"}: ${r.text}`).join("\n") + "\n";
}
