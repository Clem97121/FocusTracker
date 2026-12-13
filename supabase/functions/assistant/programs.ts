// Коуч сам розкладає нові програми й сайти: продуктивні / непродуктивні / суміжні (нейтральні),
// а службові й непотрібні ховає з «Застосунків». Пише в ft_programs від імені асистента:
// пристрої завантажують ці рядки з синхронізацією й застосовують, поки користувач сам
// не змінював налаштування програми (тоді перемагає його новіша зміна).

import type postgres from "npm:postgres@3.4.9";
import type {
  BetaMessage,
  BetaTool,
  MessageCreateParamsNonStreaming,
} from "npm:@anthropic-ai/sdk@0.128.0/resources/beta/messages/messages";
import { CLOUD_ASSISTANT_ID } from "./entities.ts";

type Sql = ReturnType<typeof postgres>;

export const CATEGORIES = ["Продуктивні", "Непродуктивні", "Суміжні"] as const;
const NEUTRAL = "Суміжні";
// Не частіше ніж раз на годину й не більше програм за раз — щоб не палити ліміт моделі
const CLASSIFY_EVERY_MINUTES = 60;
const MAX_PER_RUN = 40;
const LOOKBACK_DAYS = 30;
// Рядки, які пристрій уперше вивантажив без змін користувача, мають дату 1970-01-01
const UNTOUCHED = "1970-01-02T00:00:00Z";
const FOCUS_TRACKER_APP = "focustracker.app";

export async function ensureProgramsSchema(sql: Sql) {
  await sql`alter table public.ft_assistant_state add column if not exists programs_classified_at timestamptz`;
}

// Програми, які ще ніхто не розкладав: є у статистиці за останній місяць, а налаштувань
// у хмарі немає або вони початкові
async function unclassified(sql: Sql) {
  return await sql<{ app_name: string; total: number; titles: string | null }[]>`
    select h.app_name, sum(h.total_seconds)::float8 as total,
           (select string_agg(distinct left(r.title, 60), ' | ')
              from (select title from public.ft_recent_activity r
                    where r.app = h.app_name and r.title <> '' limit 3) r) as titles
    from public.ft_hourly_usage h
    left join public.ft_programs p on p.identifier = h.app_name
    where h.date >= current_date - ${LOOKBACK_DAYS}::int
      and (p.identifier is null or p.updated_at < ${UNTOUCHED}::timestamptz)
      and lower(h.app_name) <> ${FOCUS_TRACKER_APP}
    group by h.app_name
    order by total desc
    limit ${MAX_PER_RUN}`;
}

export async function classifyDue(sql: Sql): Promise<boolean> {
  const [state] = await sql`
    select programs_classified_at is null
           or programs_classified_at < now() - make_interval(mins => ${CLASSIFY_EVERY_MINUTES}) as due
    from public.ft_assistant_state where id = 1`;
  if (!state?.due) return false;
  return (await unclassified(sql)).length > 0;
}

const classifyTool: BetaTool = {
  name: "classify_programs",
  description: "Записати категорію й прихованість для кожної програми зі списку.",
  input_schema: {
    type: "object",
    properties: {
      programs: {
        type: "array",
        items: {
          type: "object",
          properties: {
            app: { type: "string", description: "Назва програми точно як у списку" },
            category: { type: "string", enum: [...CATEGORIES] },
            hidden: { type: "boolean", description: "true — службова, фонова чи непотрібна програма" },
          },
          required: ["app", "category", "hidden"],
          additionalProperties: false,
        },
      },
    },
    required: ["programs"],
    additionalProperties: false,
  },
};

const INSTRUCTIONS = `Розклади програми й сайти користувача FocusTracker за категоріями з огляду на його цілі:
- Продуктивні — те, що прямо просуває цілі (IDE, термінал, документація, навчання за темою цілей).
- Непродуктивні — розваги й те, що забирає час від цілей (ігри, ігрові лаунчери, відеосервіси, соцмережі зі стрічкою).
- Суміжні — нейтральне: месенджери, пошта, браузер без відомого сайту, файли, системні налаштування, усе, у чому не впевнений.
hidden = true лише для службових і фонових процесів, які користувач не відкриває сам: компоненти Windows,
інсталятори, оновлювачі, звіти про збої, драйверні панелі, фонові помічники. Ігри, браузери, месенджери
й усе, чим людина реально користується, не ховай. Ідентифікатори ПК — назви процесів (code, dota2),
телефона — назви програм (YouTube). Виклич classify_programs один раз для ВСІХ програм зі списку.`;

// Розкласти нові програми; повертає короткий звіт для чату або null, якщо розкладати нічого
export async function classifyNewPrograms(
  sql: Sql,
  model: string,
  goals: string,
  create: (p: MessageCreateParamsNonStreaming) => Promise<BetaMessage>,
): Promise<string | null> {
  await sql`update public.ft_assistant_state set programs_classified_at = now() where id = 1`;
  const apps = await unclassified(sql);
  if (apps.length === 0) return null;

  const list = apps.map((a) =>
    `- ${a.app_name} (${Math.round(a.total / 60)} хв за місяць${a.titles ? `; вікна: ${a.titles}` : ""})`
  ).join("\n");
  const response = await create({
    model,
    max_tokens: 4000,
    system: INSTRUCTIONS,
    tools: [classifyTool],
    tool_choice: { type: "tool", name: classifyTool.name },
    messages: [{ role: "user", content: `## Цілі користувача\n${goals || "(не задані)"}\n\n## Програми\n${list}` }],
    output_config: { effort: "low" },
  } as MessageCreateParamsNonStreaming);

  const call = response.content.find((b) => b.type === "tool_use" && b.name === classifyTool.name);
  if (!call || call.type !== "tool_use") throw new Error("Модель не розклала програми.");
  const known = new Map(apps.map((a) => [a.app_name.toLowerCase(), a.app_name]));
  const items = ((call.input as { programs?: unknown[] }).programs ?? [])
    .map((p) => p as { app?: unknown; category?: unknown; hidden?: unknown })
    .map((p) => ({
      app: known.get(String(p.app ?? "").trim().toLowerCase()),
      category: CATEGORIES.includes(p.category as typeof CATEGORIES[number]) ? String(p.category) : NEUTRAL,
      hidden: p.hidden === true,
    }))
    .filter((p): p is { app: string; category: string; hidden: boolean } => !!p.app);

  for (const p of items) await writeProgram(sql, p.app, p.category, p.hidden, true);
  return report(items);
}

function report(items: { app: string; category: string; hidden: boolean }[]): string | null {
  if (items.length === 0) return null;
  const lines = ["Розклав нові програми (якщо щось не так — напиши, виправлю):"];
  for (const category of CATEGORIES) {
    const apps = items.filter((p) => !p.hidden && p.category === category).map((p) => p.app);
    if (apps.length) lines.push(`${category}: ${apps.join(", ")}`);
  }
  const hidden = items.filter((p) => p.hidden).map((p) => p.app);
  if (hidden.length) lines.push(`Сховав як службові: ${hidden.join(", ")}`);
  return lines.join("\n");
}

// onlyUntouched: не перетирати те, що користувач уже налаштував сам
async function writeProgram(sql: Sql, app: string, category: string, hidden: boolean, onlyUntouched: boolean) {
  await sql`
    insert into public.ft_programs (identifier, category, is_tracked, is_hidden, ignore_idle, updated_at, updated_by, synced_at)
    values (${app}, ${category}, true, ${hidden}, false, now(), ${CLOUD_ASSISTANT_ID}, now())
    on conflict (identifier) do update
    set category = excluded.category, is_hidden = excluded.is_hidden,
        updated_at = now(), updated_by = excluded.updated_by, synced_at = now()
    where not ${onlyUntouched} or public.ft_programs.updated_at < ${UNTOUCHED}::timestamptz`;
}

// На прохання користувача в чаті: змінити категорію або сховати / показати програму
export const programTools: BetaTool[] = [{
  name: "set_program",
  description: "Змінити категорію програми чи сайту (Продуктивні / Непродуктивні / Суміжні) і/або сховати її з «Застосунків» " +
    "чи повернути. Лише на прохання користувача. Назва — як у статистиці (процес ПК або назва програми телефона чи сайту).",
  input_schema: {
    type: "object",
    properties: {
      app: { type: "string" },
      category: { type: "string", enum: [...CATEGORIES], description: "Необов'язково: лишити як є" },
      hidden: { type: "boolean", description: "Необов'язково: лишити як є" },
    },
    required: ["app"],
    additionalProperties: false,
  },
}];

export async function executeProgramTool(sql: Sql, name: string, input: Record<string, unknown>): Promise<string | null> {
  if (name !== "set_program") return null;
  const wanted = String(input.app ?? "").trim();
  if (!wanted) throw new Error("Не вказано програму.");
  const [match] = await sql<{ name: string; category: string | null; hidden: boolean | null }[]>`
    select n.name, p.category, p.is_hidden as hidden
    from (select identifier as name from public.ft_programs
          union select distinct app_name from public.ft_hourly_usage where date >= current_date - 60) n
    left join public.ft_programs p on p.identifier = n.name
    where lower(n.name) = lower(${wanted})
    limit 1`;
  if (!match) throw new Error(`Програми «${wanted}» немає в статистиці.`);
  const category = CATEGORIES.includes(input.category as typeof CATEGORIES[number])
    ? String(input.category) : match.category ?? NEUTRAL;
  const hidden = typeof input.hidden === "boolean" ? input.hidden : match.hidden ?? false;
  await writeProgram(sql, match.name, category, hidden, false);
  return `«${match.name}»: ${category}${hidden ? ", приховано" : ""}. Застосується на пристроях з наступною синхронізацією.`;
}
