// Семантичний пошук у пам'яті Коуча: за змістом, а не за точними словами.
// «Коли я вигорав» знайде день, де записано «весь день лежав, нічого не хотілось», хоча слова «вигорання» там немає.
//
// Кожен запис щоденника, підсумок тижня/місяця/року (history.ts) і змістовне повідомлення користувача в чаті
// перетворюємо на вектор (ембедінг Gemini, безкоштовний рівень, той самий GEMINI_API_KEY) і зберігаємо
// в ft_coach_embeddings (розширення pgvector). Запит теж стає вектором, і шукаємо найближчі за косинусною відстанню.
// Без GEMINI_API_KEY або pgvector усе тихо вимикається, і search_journal шукає лише за словами.

import type postgres from "npm:postgres@3.4.9";

type Sql = ReturnType<typeof postgres>;

const MODEL = "gemini-embedding-001";
const API = `https://generativelanguage.googleapis.com/v1beta/models/${MODEL}`;
const DIMENSIONS = 768;
const BATCH = 50;
// За один tick індексуємо не більше стількох записів (початкове заповнення — за кілька тіків)
const MAX_PER_RUN = 200;
const MIN_CHAT_CHARS = 25;
const MAX_TEXT_CHARS = 2000;
// Найдальший збіг, який ще показуємо (косинусна відстань: 0 — те саме, 1 — нічого спільного)
const MAX_DISTANCE = 0.6;

let ready: boolean | undefined;
// Схема, де живе pgvector: у Supabase зазвичай extensions, але його могли ввімкнути й у public
let vectorSchema = "extensions";

function apiKey(): string | null {
  return Deno.env.get("GEMINI_API_KEY")?.trim() || null;
}

// true — пошук доступний (є ключ і pgvector)
export async function ensureSemanticSchema(sql: Sql): Promise<boolean> {
  if (ready !== undefined) return ready;
  if (!apiKey()) return ready = false;
  try {
    await sql.unsafe(`create extension if not exists vector with schema extensions`);
    const [ext] = await sql`select extnamespace::regnamespace::text as schema from pg_extension where extname = 'vector'`;
    vectorSchema = String(ext?.schema ?? "extensions").replace(/[^a-z_]/gi, "");
    await sql.unsafe(`
      create table if not exists public.ft_coach_embeddings (
        kind text not null check (kind in ('journal', 'summary', 'chat')),
        ref text not null,
        date date not null,
        text_hash text not null,
        embedding ${vectorSchema}.vector(${DIMENSIONS}) not null,
        primary key (kind, ref)
      );
      alter table public.ft_coach_embeddings enable row level security;`);
    ready = true;
  } catch (e) {
    console.error("pgvector недоступний, семантичний пошук вимкнено", e);
    ready = false;
  }
  return ready;
}

// Нові й змінені записи → вектори. Викликається з tick; дешево, коли нового нічого
export async function indexMemory(sql: Sql): Promise<number> {
  if (!(await ensureSemanticSchema(sql))) return 0;
  const pending = await sql`
    with source as (
      select 'journal' as kind, date::text as ref, date, summary as text from public.ft_coach_journal
      union all
      select 'summary', period || ':' || start_date::text, start_date, period || ' ' || start_date::text || ': ' || summary
      from public.ft_coach_summaries
      union all
      select 'chat', id::text, created_at::date, text from public.ft_assistant_messages
      where role = 'user' and kind = 'chat' and length(text) >= ${MIN_CHAT_CHARS})
    select s.kind, s.ref, s.date::text as date, s.text, md5(s.text) as hash
    from source s left join public.ft_coach_embeddings e on e.kind = s.kind and e.ref = s.ref
    where e.text_hash is distinct from md5(s.text)
    order by s.date desc limit ${MAX_PER_RUN}`;
  for (let i = 0; i < pending.length; i += BATCH) {
    const batch = pending.slice(i, i + BATCH);
    const vectors = await embed(batch.map((r) => String(r.text)), "RETRIEVAL_DOCUMENT");
    for (let j = 0; j < batch.length; j++) {
      const r = batch[j];
      await sql`
        insert into public.ft_coach_embeddings (kind, ref, date, text_hash, embedding)
        values (${r.kind}, ${r.ref}, ${r.date}::date, ${r.hash}, ${literal(vectors[j])}::${sql.unsafe(vectorSchema)}.vector)
        on conflict (kind, ref) do update set date = excluded.date, text_hash = excluded.text_hash, embedding = excluded.embedding`;
    }
  }
  return pending.length;
}

// Найближчі за змістом записи; null — семантичний пошук недоступний
export async function semanticSearch(
  sql: Sql, query: string, from: string, to: string, limit = 8,
): Promise<{ kind: string; ref: string; date: string; text: string; distance: number }[] | null> {
  if (!query || !(await ensureSemanticSchema(sql))) return null;
  const [vector] = await embed([query], "RETRIEVAL_QUERY");
  const rows = await sql`
    select e.kind, e.ref, e.date::text as date, e.embedding operator(${sql.unsafe(vectorSchema)}.<=>) ${literal(vector)}::${sql.unsafe(vectorSchema)}.vector as distance,
           coalesce(j.summary, s.period || ' від ' || s.start_date::text || ': ' || s.summary, m.text) as text
    from public.ft_coach_embeddings e
      left join public.ft_coach_journal j on e.kind = 'journal' and j.date::text = e.ref
      left join public.ft_coach_summaries s on e.kind = 'summary' and s.period || ':' || s.start_date::text = e.ref
      left join public.ft_assistant_messages m on e.kind = 'chat' and m.id::text = e.ref
    where e.date between ${from}::date and ${to}::date
    order by distance limit ${limit}`;
  return rows
    .filter((r) => r.text && Number(r.distance) <= MAX_DISTANCE)
    .map((r) => ({ kind: r.kind, ref: r.ref, date: r.date, text: String(r.text), distance: Number(r.distance) }));
}

async function embed(texts: string[], taskType: "RETRIEVAL_DOCUMENT" | "RETRIEVAL_QUERY"): Promise<number[][]> {
  const response = await fetch(`${API}:batchEmbedContents`, {
    method: "POST",
    headers: { "content-type": "application/json", "x-goog-api-key": apiKey()! },
    body: JSON.stringify({
      requests: texts.map((text) => ({
        model: `models/${MODEL}`,
        content: { parts: [{ text: text.slice(0, MAX_TEXT_CHARS) }] },
        taskType,
        outputDimensionality: DIMENSIONS,
      })),
    }),
  });
  if (!response.ok) throw new Error(`Gemini embeddings ${response.status}: ${(await response.text()).slice(0, 300)}`);
  const body = await response.json() as { embeddings?: { values?: number[] }[] };
  const vectors = (body.embeddings ?? []).map((e) => normalize(e.values ?? []));
  if (vectors.length !== texts.length || vectors.some((v) => v.length !== DIMENSIONS)) {
    throw new Error("Gemini embeddings: неочікувана відповідь");
  }
  return vectors;
}

// Укорочені (не 3072) вектори Gemini не нормовані — нормуємо самі
function normalize(v: number[]): number[] {
  const norm = Math.sqrt(v.reduce((s, x) => s + x * x, 0)) || 1;
  return v.map((x) => x / norm);
}

function literal(v: number[]): string {
  return `[${v.map((x) => x.toFixed(6)).join(",")}]`;
}
