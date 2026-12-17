// Доступ «лише на читання» до бази FocusTracker для Claude (сесії розробки в хмарі).
//
// POST {"sql": "select ... "} з заголовком x-claude-key = секрет функції CLAUDE_READ_KEY.
// Запит (лише select/with) виконується одним оператором у транзакції READ ONLY з тайм-аутом 15 с, тож нічого
// змінити не може. Без секрету CLAUDE_READ_KEY функція відхиляє всі запити.
// Відповідь: {"rows": [...]} (не більше 500 рядків) або {"error": "..."}.

import postgres from "npm:postgres@3.4.9";

const MAX_ROWS = 500;

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
}

function sameKey(a: string, b: string): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return diff === 0;
}

Deno.serve(async (req) => {
  const key = Deno.env.get("CLAUDE_READ_KEY") ?? "";
  if (key.length < 24) return json({ error: "CLAUDE_READ_KEY is not set" }, 503);
  if (!sameKey(req.headers.get("x-claude-key") ?? "", key)) return json({ error: "forbidden" }, 403);
  if (req.method !== "POST") return json({ error: "use POST" }, 405);

  let query = "";
  try {
    query = String((await req.json()).sql ?? "").trim().replace(/;\s*$/, "");
  } catch {
    return json({ error: "body must be JSON {\"sql\": \"...\"}" }, 400);
  }
  if (!query) return json({ error: "empty sql" }, 400);

  const sql = postgres(Deno.env.get("SUPABASE_DB_URL")!, { max: 1, prepare: false });
  try {
    const rows = await sql.begin("read only", async (tx) => {
      await tx`set local statement_timeout = '15s'`;
      // Параметр $1 змушує драйвер іти розширеним протоколом, а він не приймає кількох операторів
      // в одному запиті: «commit; delete …» не пройде. Обгортка ще й обмежує кількість рядків.
      return await tx.unsafe(`select * from (${query}) as q limit $1`, [MAX_ROWS + 1]);
    });
    return json({ rows: Array.from(rows).slice(0, MAX_ROWS), truncated: rows.length > MAX_ROWS });
  } catch (e) {
    return json({ error: e instanceof Error ? e.message : String(e) }, 400);
  } finally {
    await sql.end({ timeout: 2 });
  }
});
