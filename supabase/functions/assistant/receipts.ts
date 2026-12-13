// Покупки з Receipt Scanner (окремий проєкт: Telegram-бот, що розпізнає чеки, github.com/Clem97121/Receipt-Scanner-Clem).
// Коуч лише читає його базу Postgres: що й де куплено, витрати за категоріями. Сам сканер не змінюється.
//
// Секрети функції (необов'язкові; без RECEIPTS_DB_URL розділу просто немає):
//   RECEIPTS_DB_URL   — адреса бази сканера (той самий DATABASE_URL, можна з префіксом postgresql+asyncpg://);
//                        краще окремий користувач лише з правом select;
//   RECEIPTS_USER_ID  — Telegram id користувача, якщо в базі є чеки інших людей (родина).

import postgres from "npm:postgres@3.4.9";
import type { BetaTool } from "npm:@anthropic-ai/sdk@0.128.0/resources/beta/messages/messages";

type Sql = ReturnType<typeof postgres>;

const DAYS_IN_CONTEXT = 7;
const FOOD_CATEGORIES = ["Groceries", "Cafe & Dining"];
const FOOD_ITEMS_IN_CONTEXT = 30;

let db: Sql | null | undefined;

function receiptsDb(): Sql | null {
  if (db !== undefined) return db;
  const url = Deno.env.get("RECEIPTS_DB_URL")?.trim();
  if (!url) return db = null;
  // Рядок Neon «як є»: прибираємо префікс SQLAlchemy і channel_binding, якого postgres.js не знає
  const parsed = new URL(url.replace(/^postgres(ql)?\+\w+:\/\//, "postgresql://"));
  parsed.searchParams.delete("channel_binding");
  if (!parsed.searchParams.has("sslmode")) parsed.searchParams.set("sslmode", "require");
  db = postgres(parsed.toString(), { max: 1, prepare: false, connect_timeout: 5, idle_timeout: 20 });
  return db;
}

function userId(): string | null {
  const id = Deno.env.get("RECEIPTS_USER_ID")?.trim();
  return id && /^\d+$/.test(id) ? id : null;
}

// Лише читання: Коуч нічого не змінює в базі сканера
function readOnly<T>(sql: Sql, work: (tx: Sql) => Promise<T>): Promise<T> {
  return sql.begin("read only", (tx) => work(tx as unknown as Sql)) as Promise<T>;
}

// Витрати за тиждень за категоріями і що з їжі купував останні дні; "" — сканер не підключено
export async function describeReceipts(today: string): Promise<string> {
  const sql = receiptsDb();
  if (!sql) return "";
  const user = userId();
  try {
    const from = addDays(today, -DAYS_IN_CONTEXT);
    const { byCategory, food } = await readOnly(sql, async (sql) => ({ byCategory: await sql`
      select i.category, r.currency, sum(i.total_price)::float as total
      from receipt_items i join receipts r on r.id = i.receipt_id
      where r.date > ${from}::date and r.date <= ${today}::date
        and (${user}::bigint is null or r.user_id = ${user}::bigint)
      group by i.category, r.currency order by total desc`, food: await sql`
      select r.date::text as date, coalesce(r.store_name, '?') as store, i.name, i.quantity::float as quantity,
             i.total_price::float as price, r.currency
      from receipt_items i join receipts r on r.id = i.receipt_id
      where r.date > ${addDays(today, -3)}::date and r.date <= ${today}::date
        and i.category in ${sql(FOOD_CATEGORIES)} and i.total_price > 0
        and (${user}::bigint is null or r.user_id = ${user}::bigint)
      order by r.date desc, r.id desc, i.id limit ${FOOD_ITEMS_IN_CONTEXT}` }));

    const lines = [`## Покупки (чеки з Receipt Scanner)`, `Витрати за ${DAYS_IN_CONTEXT} днів:`];
    lines.push(byCategory.length === 0
      ? "(чеків немає)"
      : byCategory.map((c) => `${c.category} ${money(c.total)} ${c.currency}`).join(", "));
    lines.push("Їжа з чеків за 3 дні (куплено, не обов'язково з'їдено):");
    lines.push(food.length === 0
      ? "(немає)"
      : food.map((f) => `- ${f.date.slice(8, 10)}.${f.date.slice(5, 7)} ${f.store}: ${f.name}` +
        `${f.quantity !== 1 ? ` ×${f.quantity}` : ""} — ${money(f.price)} ${f.currency}`).join("\n"));
    lines.push("Старіші покупки — через search_purchases.");
    return lines.join("\n") + "\n";
  } catch (e) {
    return `## Покупки\n(не вдалося прочитати базу Receipt Scanner: ${e instanceof Error ? e.message : String(e)})\n`;
  }
}

export const receiptTools: BetaTool[] = [
  {
    name: "search_purchases",
    description: "Знайти покупки в чеках користувача (Receipt Scanner): за словом у назві товару чи магазину, категорією, періодом. " +
      "Повертає товари й підсумок.",
    input_schema: {
      type: "object",
      properties: {
        query: { type: "string", description: "Слово в назві товару чи магазину (необов'язково), напр. «energy», «Lidl»" },
        category: {
          type: "string",
          enum: ["Groceries", "Cafe & Dining", "Transport", "Household", "Utilities", "Entertainment", "Shopping", "Other"],
          description: "Категорія (необов'язково)",
        },
        from: { type: "string", description: "Дата від, YYYY-MM-DD (необов'язково, за замовчуванням 30 днів тому)" },
        to: { type: "string", description: "Дата до, YYYY-MM-DD (необов'язково)" },
      },
      additionalProperties: false,
    },
  },
];

export async function executeReceiptTool(name: string, input: Record<string, unknown>, today: string): Promise<string | null> {
  if (name !== "search_purchases") return null;
  const sql = receiptsDb();
  if (!sql) throw new Error("Receipt Scanner не підключено (немає секрету RECEIPTS_DB_URL).");
  const user = userId();
  const isDate = (v: unknown) => /^\d{4}-\d{2}-\d{2}$/.test(String(v ?? ""));
  const from = isDate(input.from) ? String(input.from) : addDays(today, -30);
  const to = isDate(input.to) ? String(input.to) : today;
  const query = String(input.query ?? "").trim();
  const category = String(input.category ?? "").trim();
  const rows = await readOnly(sql, (sql) => sql`
    select r.date::text as date, coalesce(r.store_name, '?') as store, i.name, i.quantity::float as quantity,
           i.total_price::float as price, r.currency, i.category
    from receipt_items i join receipts r on r.id = i.receipt_id
    where r.date between ${from}::date and ${to}::date
      and (${category} = '' or i.category = ${category})
      and (${query} = '' or i.name ilike ${"%" + query + "%"} or r.store_name ilike ${"%" + query + "%"})
      and (${user}::bigint is null or r.user_id = ${user}::bigint)
    order by r.date desc, r.id desc, i.id limit 60`);
  if (rows.length === 0) return "Нічого не знайдено.";
  const totals = new Map<string, number>();
  for (const r of rows) totals.set(r.currency, (totals.get(r.currency) ?? 0) + Number(r.price));
  return rows.map((r) => `${r.date} ${r.store}: ${r.name}${r.quantity !== 1 ? ` ×${r.quantity}` : ""} — ${money(r.price)} ${r.currency} [${r.category}]`)
    .join("\n") + `\nРазом (з показаних): ${[...totals].map(([c, t]) => `${money(t)} ${c}`).join(", ")}` +
    (rows.length === 60 ? "\n(показано перші 60, уточни пошук)" : "");
}

function money(value: unknown): string {
  return (Math.round(Number(value) * 100) / 100).toString();
}

function addDays(date: string, days: number): string {
  const t = new Date(`${date}T00:00:00Z`);
  t.setUTCDate(t.getUTCDate() + days);
  return t.toISOString().slice(0, 10);
}
