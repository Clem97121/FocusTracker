// Коуч сам веде навички й задачі: дерево навичок під цілі, маленькі задачі на день, відмітка виконаних
// і нарахування досвіду. Усе пишеться в ft_entities у форматі застосунку (CloudSyncService.Entities.cs),
// тож пристрої бачать це як зміни з іншого пристрою.
//
// ft_coach_items — що саме створив Коуч і що з цим сталося (open / done / expired / vetoed):
//   - видаляти чи змінювати без прохання він може лише своє; створене користувачем не чіпає;
//   - якщо користувач сам видалив задачу чи навичку Коуча — це вето: Коуч бачить його й не створює схожого;
//   - статистика виконання за 7 днів підказує, якого розміру задачі давати далі.

import type postgres from "npm:postgres@3.4.9";
import type { BetaTool } from "npm:@anthropic-ai/sdk@0.128.0/resources/beta/messages/messages";
import { CLOUD_ASSISTANT_ID } from "./entities.ts";
import { localParts } from "./day.ts";

type Sql = ReturnType<typeof postgres>;

const FOCUS_TRACKER_APP = "focustracker.app";
const DEFAULT_CATEGORY_COLOR = "#4A90D9";
// Скільки відкритих задач від Коуча може бути одночасно — більше лише тисне
const MAX_OPEN_COACH_TASKS = 6;
const MAX_SKILLS_PER_RUN = 4;
const MAX_TASK_DAYS = 7;
// Переглядати дерево навичок не частіше ніж раз на тиждень (і одразу, коли змінились цілі)
const GROWTH_EVERY_DAYS = 7;

interface Entity {
  id: string;
  data: Record<string, unknown>;
  updated_at: Date;
}

let schemaReady = false;

export async function ensureGrowthSchema(sql: Sql) {
  if (schemaReady) return;
  await sql.unsafe(`
    create table if not exists public.ft_coach_items (
      sync_id uuid primary key,
      kind text not null,
      title text not null,
      created_at timestamptz not null default now(),
      due_date date,
      status text not null default 'open',
      evidence text,
      xp int,
      resolved_at timestamptz
    );
    alter table public.ft_coach_items enable row level security;
    alter table public.ft_assistant_state add column if not exists growth_reviewed_at timestamptz;
    alter table public.ft_assistant_state add column if not exists growth_goals text;
    do $$ begin
      if to_regprocedure('public.ft_is_owner()') is not null then
        drop policy if exists ft_owner_read on public.ft_coach_items;
        create policy ft_owner_read on public.ft_coach_items for select to authenticated using (public.ft_is_owner());
      end if;
    end $$;`);
  schemaReady = true;
}

// ===================== Інструменти =====================

export const growthTools: BetaTool[] = [
  {
    name: "add_skill",
    description: "Створити навичку (з'явиться на сторінці «Навички» на всіх пристроях). Категорію буде створено, якщо її ще немає. " +
      "Навичка — широка сфера, у якій він росте (напр. «Kubernetes», «Гроші», «Побут», «Рух»), а не окрема дія.",
    input_schema: {
      type: "object",
      properties: {
        name: { type: "string", description: "Назва навички, напр. «Kubernetes»" },
        category: { type: "string", description: "Назва категорії навичок, напр. «DevOps», «Життя»" },
      },
      required: ["name", "category"],
      additionalProperties: false,
    },
  },
  {
    name: "add_task",
    description: "Додати задачу до списку задач (з'явиться на всіх пристроях). Задача належить наявній навичці. " +
      "Робоча задача — з programs: досвід рахується за час у цих програмах, і вона відмічається сама, коли час набрано. " +
      "Життєва задача (застелити ліжко, вийти на 10 хв на вулицю, поїсти нормально) — без programs: відмічається, коли він скаже, " +
      "що зробив (complete_task), або сам поставить галочку; досвід — за оцінкою часу × складність.",
    input_schema: {
      type: "object",
      properties: {
        title: { type: "string", description: "Коротка конкретна дія, напр. «Застелити ліжко» чи «Прочитати 1 розділ про Docker networking»" },
        skill_name: { type: "string", description: "Назва наявної навички" },
        estimated_minutes: { type: "integer", description: "Оцінка тривалості в хвилинах" },
        difficulty: { type: "integer", description: "Складність 1–10 (необов'язково, за замовчуванням 2)" },
        why: { type: "string", description: "Одним реченням: навіщо це і як пов'язано з ціллю (побачить в описі задачі)" },
        days: { type: "integer", description: "Скільки днів задача актуальна (1 — лише сьогодні, до 7). За замовчуванням 1." },
        programs: {
          type: "array",
          items: { type: "string" },
          description: "Лише для задач за комп'ютером: ідентифікатори процесів (code, WindowsTerminal) або назви сайтів " +
            "(Djinni, LinkedIn, GitHub), як у статистиці. Для життєвих задач — не вказуй.",
        },
      },
      required: ["title", "skill_name", "estimated_minutes"],
      additionalProperties: false,
    },
  },
  {
    name: "complete_task",
    description: "Відмітити задачу виконаною й нарахувати досвід навичці. Лише коли він сказав, що зробив, " +
      "або це однозначно видно з активності чи місць (напр. був у залі — «Сходити в зал»).",
    input_schema: {
      type: "object",
      properties: {
        title: { type: "string", description: "Назва задачі або її частина" },
        evidence: { type: "string", description: "Звідки відомо: «сам сказав», «45 хв у VS Code»…" },
      },
      required: ["title", "evidence"],
      additionalProperties: false,
    },
  },
  {
    name: "update_task",
    description: "Змінити відкриту задачу: зменшити, перейменувати, продовжити. Свої задачі — коли бачиш, що вона завелика чи застрягла; " +
      "задачі користувача — лише на його прохання.",
    input_schema: {
      type: "object",
      properties: {
        title: { type: "string", description: "Поточна назва задачі або її частина" },
        new_title: { type: "string" },
        estimated_minutes: { type: "integer" },
        difficulty: { type: "integer" },
        days: { type: "integer", description: "Продовжити ще на стільки днів від сьогодні (лише задачі Коуча)" },
      },
      required: ["title"],
      additionalProperties: false,
    },
  },
];

export async function executeGrowthTool(
  sql: Sql, name: string, input: Record<string, unknown>, tz: string, today: string,
): Promise<string | null> {
  switch (name) {
    case "add_skill":
      return await addSkill(sql, String(input.name ?? "").trim(), String(input.category ?? "").trim());
    case "add_task":
      return await addTask(sql, input, tz, today);
    case "complete_task":
      return await completeTask(sql, String(input.title ?? ""), String(input.evidence ?? "").trim(), tz);
    case "update_task":
      return await updateTask(sql, input, today);
    default:
      return null;
  }
}

async function addSkill(sql: Sql, name: string, category: string): Promise<string> {
  if (!name || !category) throw new Error("Потрібні назва навички й категорія");
  await ensureGrowthSchema(sql);

  const skills = await live(sql, "skill");
  if (skills.some((s) => lower(s.data.name) === lower(name))) return `Навичка «${name}» вже є.`;
  const vetoed = await sql`
    select 1 from public.ft_coach_items where kind = 'skill' and status = 'vetoed' and lower(title) = ${lower(name)}`;
  if (vetoed.length > 0) throw new Error(`Навичку «${name}» він уже видаляв — не створюй її знову, доки сам не попросить.`);

  const categories = await live(sql, "category");
  let categoryId = categories.find((c) => lower(c.data.name) === lower(category))?.id;
  if (!categoryId) {
    categoryId = await insert(sql, "category", { name: category, color: DEFAULT_CATEGORY_COLOR, sortOrder: categories.length });
  }
  const id = await insert(sql, "skill", { name, categoryId, level: 1, xp: 0 });
  await sql`insert into public.ft_coach_items (sync_id, kind, title) values (${id}::uuid, 'skill', ${name})`;
  return `Навичку «${name}» створено в категорії «${category}».`;
}

async function addTask(sql: Sql, input: Record<string, unknown>, tz: string, today: string): Promise<string> {
  await ensureGrowthSchema(sql);
  const title = String(input.title ?? "").trim();
  const skillName = String(input.skill_name ?? "").trim();
  if (!title) throw new Error("Порожня назва задачі");

  const skills = await live(sql, "skill");
  if (skills.length === 0) throw new Error("Ще немає жодної навички: спершу створи потрібну через add_skill.");
  const query = lower(skillName);
  const skill = skills.find((k) => lower(k.data.name) === query)
    ?? skills.find((k) => query.length > 0 && lower(k.data.name).includes(query));
  if (!skill) {
    throw new Error(`Навички «${skillName}» немає. Наявні: ${skills.map((k) => k.data.name).join(", ")}. Візьми одну з них або створи add_skill.`);
  }

  const tasks = await live(sql, "task");
  if (tasks.some((t) => !t.data.completed && lower(t.data.title) === lower(title))) return `Задача «${title}» вже є серед відкритих.`;
  const [open] = await sql`select count(*)::int as n from public.ft_coach_items where kind = 'task' and status = 'open'`;
  if (open.n >= MAX_OPEN_COACH_TASKS) {
    throw new Error(`Відкритих задач від тебе вже ${open.n} — більше не додавай, краще зменш чи прибери старі (update_task).`);
  }

  const programs = [...new Set((Array.isArray(input.programs) ? input.programs : [])
    .map((p) => String(p).trim())
    .filter((p) => p && p.toLowerCase() !== FOCUS_TRACKER_APP))];
  const days = clamp(input.days, 1, MAX_TASK_DAYS, 1);
  const why = String(input.why ?? "").trim();
  const doc = {
    title,
    description: why ? `Від Коуча: ${why}` : "Від Коуча",
    skillId: skill.id,
    estimatedMinutes: clamp(input.estimated_minutes, 1, 600, 15),
    difficulty: clamp(input.difficulty, 1, 10, 2),
    // Застосунок зберігає дату створення за місцевим часом, без зсуву
    dateCreated: localParts(new Date(), tz).iso + ":00",
    completed: false,
    earnedXp: null,
    activeSeconds: null,
    isPassive: false,
    programs,
  };
  const id = await insert(sql, "task", doc);
  await sql`
    insert into public.ft_coach_items (sync_id, kind, title, due_date)
    values (${id}::uuid, 'task', ${title}, ${today}::date + ${days - 1}::int)`;
  return `Задачу «${title}» додано до навички «${skill.data.name}»` +
    (programs.length > 0 ? ` (програми: ${programs.join(", ")}; відмітиться сама, коли набереться час).` : " (життєва: відмітиться, коли він скаже чи поставить галочку).");
}

async function completeTask(sql: Sql, title: string, evidence: string, tz: string): Promise<string> {
  await ensureGrowthSchema(sql);
  const task = await findOpenTask(sql, title);
  const xp = await finish(sql, task, evidence || "сам сказав", tz);
  return `Задачу «${task.data.title}» виконано, +${xp} XP.`;
}

async function updateTask(sql: Sql, input: Record<string, unknown>, today: string): Promise<string> {
  await ensureGrowthSchema(sql);
  const task = await findOpenTask(sql, String(input.title ?? ""));
  const data = { ...task.data };
  const changes: string[] = [];
  const newTitle = String(input.new_title ?? "").trim();
  if (newTitle) { data.title = newTitle; changes.push(`назва «${newTitle}»`); }
  if (input.estimated_minutes != null) { data.estimatedMinutes = clamp(input.estimated_minutes, 1, 600, 15); changes.push(`~${data.estimatedMinutes} хв`); }
  if (input.difficulty != null) { data.difficulty = clamp(input.difficulty, 1, 10, 2); changes.push(`складність ${data.difficulty}`); }
  if (changes.length > 0) await save(sql, "task", task.id, data);

  if (input.days != null || newTitle) {
    const days = clamp(input.days, 1, MAX_TASK_DAYS, 1);
    const [item] = await sql`
      update public.ft_coach_items
      set title = coalesce(${newTitle || null}, title),
          due_date = case when ${input.days != null} then ${today}::date + ${days - 1}::int else due_date end
      where sync_id = ${task.id}::uuid returning 1`;
    if (item && input.days != null) changes.push(`актуальна ${days} дн.`);
  }
  if (changes.length === 0) return "Нічого не змінено.";
  return `Задачу «${task.data.title}» змінено: ${changes.join(", ")}.`;
}

// ===================== Без моделі: щохвилинне обслуговування (тик) =====================

// Робить усе, що не потребує моделі: вето, виконання за часом у програмах, досвід за життєві задачі,
// прибирання прострочених задач Коуча. Повертає короткі повідомлення для чату (без push).
export async function maintainGrowth(sql: Sql, tz: string, today: string): Promise<string[]> {
  await ensureGrowthSchema(sql);
  const notes: string[] = [];
  const items = await sql`
    select i.sync_id::text as id, i.kind, i.title, i.due_date::text as due_date,
           e.data, e.deleted, e.updated_by::text as updated_by, e.updated_at
    from public.ft_coach_items i
    left join public.ft_entities e on e.sync_id = i.sync_id and e.kind = i.kind
    where i.status = 'open'`;

  for (const item of items) {
    // Користувач сам видалив — вето. Наше власне видалення (прострочене) позначається інакше нижче
    if (item.deleted || item.data == null) {
      if (item.updated_by !== CLOUD_ASSISTANT_ID) {
        await sql`update public.ft_coach_items set status = 'vetoed', resolved_at = now() where sync_id = ${item.id}::uuid`;
      }
      continue;
    }
    if (item.kind !== "task") continue;
    const task: Entity = { id: item.id, data: item.data, updated_at: item.updated_at };

    // Галочку поставив сам на пристрої: робочій задачі XP порахував пристрій, життєвій — даємо ми
    if (task.data.completed) {
      const programs = asList(task.data.programs);
      let xp = Number(task.data.earnedXp) || 0;
      if (programs.length === 0 && xp === 0) {
        xp = await award(sql, task, estimateXp(task.data), tz);
      }
      await sql`
        update public.ft_coach_items set status = 'done', evidence = 'поставив галочку', xp = ${xp}, resolved_at = now()
        where sync_id = ${item.id}::uuid`;
      continue;
    }

    // Робоча задача: набрав оцінений час у її програмах — виконано
    const programs = asList(task.data.programs);
    if (programs.length > 0) {
      const minutes = await minutesInPrograms(sql, programs, String(task.data.dateCreated ?? ""));
      const estimate = Number(task.data.estimatedMinutes) || 15;
      if (minutes >= estimate) {
        const xp = await finish(sql, task, `${minutes} хв у ${programs.join(", ")}`, tz);
        notes.push(`✅ «${task.data.title}» — ${minutes} хв у ${programs.join(", ")}, +${xp} XP.`);
        continue;
      }
    }

    // Прострочена задача Коуча: прибираємо зі списку, щоб не висіла докором; він бачить це в статистиці
    if (item.due_date && item.due_date < today) {
      await sql`
        update public.ft_entities
        set data = null, deleted = true, updated_at = now(), updated_by = ${CLOUD_ASSISTANT_ID}, synced_at = now()
        where kind = 'task' and sync_id = ${item.id}::uuid`;
      await sql`update public.ft_coach_items set status = 'expired', resolved_at = now() where sync_id = ${item.id}::uuid`;
    }
  }
  return notes;
}

// Переглянути дерево навичок: коли змінились цілі, коли навичок немає зовсім, або раз на тиждень
export async function growthDue(sql: Sql, goals: string): Promise<boolean> {
  await ensureGrowthSchema(sql);
  if (!goals.trim()) return false;
  const [state] = await sql`
    select growth_goals, growth_reviewed_at is null
           or growth_reviewed_at < now() - make_interval(days => ${GROWTH_EVERY_DAYS}) as stale
    from public.ft_assistant_state where id = 1`;
  return state.growth_goals !== goals || !!state.stale;
}

export async function markGrowthReviewed(sql: Sql, goals: string) {
  await sql`update public.ft_assistant_state set growth_reviewed_at = now(), growth_goals = ${goals} where id = 1`;
}

export const GROWTH_TASK =
  "Перегляд дерева навичок. Навички — це сфери, у яких він росте під свої цілі (див. «Цілі користувача», профіль і щоденник). " +
  "Подивись розділ «Навички й задачі»: чи покриває дерево всі поточні цілі й базові життєві речі, які йому зараз потрібні " +
  "(побут, рух, сон, їжа, гроші — лише те, що справді стосується його, судячи з профілю й даних). " +
  `Створи відсутні через add_skill (не більше ${MAX_SKILLS_PER_RUN} за раз; широкі сфери, а не окремі дії; категорії — 2–4 загальні, напр. «Кар'єра», «Життя»). ` +
  "Нічого не видаляй і не перейменовуй: навички користувача — його. Навички, які він видаляв («вето»), не створюй знову. " +
  "Якщо дерево вже добре — нічого не створюй. Якщо щось створив — наприкінці одним коротким текстом (без інструментів, 1–3 речення) " +
  "поясни, що й навіщо додав і що він може будь-що видалити, якщо не підходить. Цей текст побачить у чаті.";

// Як Коуч веде задачі в ранковому плані — додається до завдання plan
export const PLAN_TASKS =
  "\nПеред повідомленням подбай про задачі на сьогодні (add_task): 2–4 маленькі конкретні кроки — те саме, що буде в плані. " +
  "Обов'язково одна-дві життєві базові дії без програм (застелити ліжко, вийти надвір на 10 хв, нормально поїсти, душ, прибрати стіл) " +
  "і одна-дві кроки до цілі №1. Розмір — за станом: дивись сон, «Навички й задачі» (скільки твоїх задач він виконує) і профіль. " +
  "Якщо він виконує менше половини або йому зараз важко (видно з профілю, щоденника чи чату) — лише крихітні кроки на 5–15 хв, " +
  "складність 1–2, не більше трьох; краще одна виконана задача, ніж п'ять проігнорованих. Коли виконує майже все — можна трохи більше. " +
  "Не дублюй відкриті задачі; застряглу задачу краще зменш (update_task), ніж створюй нову. Якщо потрібної навички немає — спершу add_skill. " +
  "У плані перелічи ці задачі як пункти.";

// ===================== Контекст =====================

export async function describeGrowth(sql: Sql, tz: string, dayStart: string): Promise<string> {
  await ensureGrowthSchema(sql);
  const categories = new Map((await live(sql, "category")).map((c) => [c.id, String(c.data.name)]));
  const skills = await live(sql, "skill");
  const skillNames = new Map(skills.map((s) => [s.id, String(s.data.name)]));
  const coach = await sql`
    select sync_id::text as id, kind, title, status, due_date::text as due_date, evidence, xp, created_at, resolved_at
    from public.ft_coach_items
    where status = 'open' or resolved_at > now() - interval '7 days' or (kind = 'skill' and status = 'vetoed')`;
  const coachIds = new Set(coach.filter((c) => c.status === "open").map((c) => c.id as string));
  const due = new Map(coach.map((c) => [c.id as string, c.due_date as string | null]));

  const lines: string[] = ["Навички (категорія: навичка рівень/XP; * — створена тобою):"];
  if (skills.length === 0) lines.push("(немає жодної навички)");
  const byCategory = new Map<string, string[]>();
  for (const s of skills) {
    const cat = categories.get(String(s.data.categoryId)) ?? "?";
    const mine = coach.some((c) => c.id === s.id && c.kind === "skill") ? "*" : "";
    byCategory.set(cat, [...(byCategory.get(cat) ?? []), `${s.data.name}${mine} р.${s.data.level ?? 1} (${s.data.xp ?? 0} XP)`]);
  }
  for (const [cat, list] of byCategory) lines.push(`- ${cat}: ${list.join(", ")}`);

  const tasks = await live(sql, "task");
  const open = tasks.filter((t) => !t.data.completed);
  const doneToday = tasks.filter((t) => t.data.completed && localParts(t.updated_at, tz).iso >= dayStart);
  lines.push("", `Відкриті задачі (${open.length}):`);
  if (open.length === 0) lines.push("(немає)");
  for (const t of open.slice(0, 20)) {
    const d = t.data;
    const created = typeof d.dateCreated === "string" ? `${d.dateCreated.slice(8, 10)}.${d.dateCreated.slice(5, 7)}` : "?";
    const who = coachIds.has(t.id) ? `твоя, до ${fmtDate(due.get(t.id))}` : "його";
    const programs = asList(d.programs);
    const where = programs.length > 0 ? `програми: ${programs.join(", ")}` : "життєва";
    lines.push(`- ${d.title} [${skillNames.get(String(d.skillId)) ?? "?"}], ~${d.estimatedMinutes} хв, скл. ${d.difficulty}, ${where}; ${who}, створено ${created}`);
  }
  lines.push(`Виконано сьогодні: ${doneToday.length === 0 ? "нічого" : doneToday.map((t) => `«${t.data.title}»`).join(", ")}`);

  const recent = coach.filter((c) => c.kind === "task" && c.status !== "open");
  const done = recent.filter((c) => c.status === "done");
  const expired = recent.filter((c) => c.status === "expired");
  const vetoed = coach.filter((c) => c.status === "vetoed");
  lines.push("", `Твої задачі за 7 днів: виконано ${done.length}, не зроблено й прибрано ${expired.length}, видалив сам ${vetoed.filter((c) => c.kind === "task").length}.`);
  if (expired.length > 0) lines.push(`Не зробив: ${expired.slice(-6).map((c) => `«${c.title}»`).join(", ")}`);
  if (vetoed.length > 0) lines.push(`Вето (сам видалив — схожого не створюй): ${vetoed.slice(-10).map((c) => `«${c.title}»`).join(", ")}`);
  return lines.join("\n") + "\n";
}

// ===================== Допоміжне =====================

async function findOpenTask(sql: Sql, title: string): Promise<Entity> {
  const query = lower(title);
  if (!query) throw new Error("Порожня назва задачі");
  const open = (await live(sql, "task")).filter((t) => !t.data.completed);
  const exact = open.filter((t) => lower(t.data.title) === query);
  const found = exact.length > 0 ? exact : open.filter((t) => lower(t.data.title).includes(query));
  if (found.length === 0) throw new Error(`Відкритої задачі «${title}» немає. Відкриті: ${open.map((t) => t.data.title).join("; ") || "(немає)"}`);
  if (found.length > 1) throw new Error(`Під «${title}» підходять кілька: ${found.map((t) => t.data.title).join("; ")}. Уточни.`);
  return found[0];
}

// Завершити задачу від імені Коуча: робоча — за часом у програмах (як на ПК, 1 XP за хвилину × складність),
// життєва або без виміряного часу — за оцінкою
async function finish(sql: Sql, task: Entity, evidence: string, tz: string): Promise<number> {
  const programs = asList(task.data.programs);
  const estimate = Number(task.data.estimatedMinutes) || 15;
  const difficulty = Math.max(Number(task.data.difficulty) || 1, 1);
  let minutes = programs.length > 0 ? await minutesInPrograms(sql, programs, String(task.data.dateCreated ?? "")) : 0;
  if (minutes <= 0) minutes = estimate;
  minutes = Math.min(minutes, estimate * 3);

  const data = { ...task.data, completed: true, activeSeconds: minutes * 60 };
  await save(sql, "task", task.id, data);
  const xp = await award(sql, { ...task, data }, minutes * difficulty, tz);
  await sql`
    update public.ft_coach_items set status = 'done', evidence = ${evidence}, xp = ${xp}, resolved_at = now()
    where sync_id = ${task.id}::uuid and status = 'open'`;
  return xp;
}

// Досвід навичці (рівні — як Skill.XpForLevel: 100 × рівень) і запис в історію XP
async function award(sql: Sql, task: Entity, xp: number, tz: string): Promise<number> {
  xp = Math.max(Math.round(xp), 0);
  await save(sql, "task", task.id, { ...task.data, earnedXp: xp });
  if (xp === 0) return 0;

  const [skill] = await sql`
    select sync_id::text as id, data from public.ft_entities
    where kind = 'skill' and sync_id = ${String(task.data.skillId)}::uuid and not deleted and data is not null`;
  if (skill) {
    const data = { ...(skill.data as Record<string, unknown>) };
    let level = Math.max(Number(data.level) || 1, 1);
    let total = (Number(data.xp) || 0) + xp;
    while (total >= 100 * level) { total -= 100 * level; level++; }
    await save(sql, "skill", skill.id as string, { ...data, level, xp: total });
  }
  await insert(sql, "xp", { taskId: task.id, xpEarned: xp, recordedAt: localParts(new Date(), tz).iso + ":00" });
  return xp;
}

function estimateXp(data: Record<string, unknown>): number {
  return (Number(data.estimatedMinutes) || 15) * Math.max(Number(data.difficulty) || 1, 1);
}

// Активні хвилини в програмах задачі після години її створення (погодинна статистика всіх пристроїв;
// годину створення не рахуємо, щоб задача не «виконалась» одразу за час, проведений до неї)
async function minutesInPrograms(sql: Sql, programs: string[], createdLocal: string): Promise<number> {
  const created = createdLocal.slice(0, 13); // ГГГГ-ММ-ДДTГГ
  if (created.length < 13) return 0;
  const [row] = await sql`
    select coalesce(sum(active_seconds), 0)::float8 as seconds from public.ft_hourly_usage
    where lower(app_name) = any(${sql.array(programs.map((p) => p.toLowerCase()))})
      and (date::text || 'T' || lpad(hour::text, 2, '0')) > ${created}`;
  return Math.floor(Number(row.seconds) / 60);
}

async function live(sql: Sql, kind: string): Promise<Entity[]> {
  const rows = await sql`
    select sync_id::text as id, data, updated_at from public.ft_entities
    where kind = ${kind} and not deleted and data is not null`;
  return rows.map((r) => ({ id: r.id as string, data: r.data as Record<string, unknown>, updated_at: new Date(r.updated_at) }));
}

async function insert(sql: Sql, kind: string, doc: Record<string, unknown>): Promise<string> {
  const [row] = await sql`
    insert into public.ft_entities (kind, sync_id, data, deleted, updated_at, updated_by, synced_at)
    values (${kind}, gen_random_uuid(), ${sql.json(doc as never)}, false, now(), ${CLOUD_ASSISTANT_ID}, now())
    returning sync_id::text as id`;
  return row.id as string;
}

async function save(sql: Sql, kind: string, id: string, doc: Record<string, unknown>) {
  await sql`
    update public.ft_entities
    set data = ${sql.json(doc as never)}, updated_at = now(), updated_by = ${CLOUD_ASSISTANT_ID}, synced_at = now()
    where kind = ${kind} and sync_id = ${id}::uuid`;
}

function asList(value: unknown): string[] {
  return Array.isArray(value) ? value.map((v) => String(v)).filter((v) => v) : [];
}

function clamp(value: unknown, min: number, max: number, fallback: number): number {
  const n = Math.round(Number(value));
  return Number.isFinite(n) && n > 0 ? Math.min(Math.max(n, min), max) : fallback;
}

function lower(value: unknown): string {
  return String(value ?? "").trim().toLowerCase();
}

function fmtDate(date: string | null | undefined): string {
  return date ? `${date.slice(8, 10)}.${date.slice(5, 7)}` : "?";
}
