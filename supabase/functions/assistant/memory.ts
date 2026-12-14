// Пам'ять Коуча про користувача — три рівні в базі:
//   ft_coach_profile — профіль «хто ти» за розділами; завжди в контексті, Коуч дописує й переписує його;
//   ft_coach_journal — щоденник: короткий підсумок кожного дня; останній тиждень у контексті, старіше — пошуком;
//   щотижнева переробка — Коуч перечитує тиждень щоденника і оновлює профіль (узагальнює, прибирає застаріле).
// Довгострокова історія (цифри по днях, підсумки тижнів/місяців/років) — у history.ts.
// Таблиці створює сама функція (вона працює від імені власника бази); пристрої можуть їх читати.

import type postgres from "npm:postgres@3.4.9";
import { semanticSearch } from "./semantic.ts";
import type { BetaTool } from "npm:@anthropic-ai/sdk@0.128.0/resources/beta/messages/messages";

type Sql = ReturnType<typeof postgres>;

const SECTION_MAX_CHARS = 1500;
const JOURNAL_DAYS_IN_CONTEXT = 7;

export const SECTIONS: Record<string, string> = {
  about: "Хто він: робота, навчання, життєві обставини, люди поруч",
  goals: "Що для нього важливо і чому (глибше, ніж список цілей)",
  patterns: "Звички й закономірності: коли продуктивний, як і на що прокрастинує",
  works: "Що допомагає: які підходи, формулювання, нагадування спрацьовують",
  fails: "Що не працює або дратує",
  agreements: "Домовленості й обіцянки (з датами)",
  notes: "Інше",
};

let schemaReady = false;

export async function ensureMemorySchema(sql: Sql) {
  if (schemaReady) return;
  await sql.unsafe(`
    create table if not exists public.ft_coach_profile (
      section text primary key,
      content text not null default '',
      updated_at timestamptz not null default now()
    );
    create table if not exists public.ft_coach_journal (
      date date primary key,
      summary text not null,
      updated_at timestamptz not null default now()
    );
    alter table public.ft_coach_profile enable row level security;
    alter table public.ft_coach_journal enable row level security;
    alter table public.ft_assistant_state add column if not exists consolidated_date date;
    alter table public.ft_assistant_state add column if not exists rules_effective jsonb;
    alter table public.ft_assistant_state add column if not exists rules_pending jsonb;
    alter table public.ft_assistant_state add column if not exists rules_pending_since date;
    alter table public.ft_assistant_state add column if not exists goals_reconciled text;
    alter table public.ft_assistant_state add column if not exists review_requested date;
    alter table public.ft_assistant_messages drop constraint if exists ft_assistant_messages_kind_check;
    alter table public.ft_assistant_messages add constraint ft_assistant_messages_kind_check
      check (kind in ('chat', 'nudge', 'ask', 'plan', 'focus', 'review', 'event'));
    do $$ begin
      if to_regprocedure('public.ft_is_owner()') is not null then
        drop policy if exists ft_owner_read on public.ft_coach_profile;
        create policy ft_owner_read on public.ft_coach_profile for select to authenticated using (public.ft_is_owner());
        drop policy if exists ft_owner_read on public.ft_coach_journal;
        create policy ft_owner_read on public.ft_coach_journal for select to authenticated using (public.ft_is_owner());
      end if;
    end $$;`);

  // Старі нотатки remember (один текст у ft_assistant_state.memory) переносимо в розділ «Інше»
  const [profileRows] = await sql`select count(*)::int as n from public.ft_coach_profile`;
  if (profileRows.n === 0) {
    const [state] = await sql`select memory from public.ft_assistant_state where id = 1`;
    const old = String(state?.memory ?? "").trim();
    if (old) await sql`insert into public.ft_coach_profile (section, content) values ('notes', ${old}) on conflict do nothing`;
  }
  schemaReady = true;
}

// Профіль і свіжий щоденник — у системний промпт
export async function describeMemory(sql: Sql, today: string): Promise<string> {
  const rows = await sql`select section, content from public.ft_coach_profile where content <> ''`;
  const bySection = new Map(rows.map((r) => [r.section as string, r.content as string]));
  const profile = Object.entries(SECTIONS)
    .filter(([key]) => bySection.has(key))
    .map(([key, title]) => `### ${title} [${key}]\n${bySection.get(key)}`)
    .join("\n\n");

  const journal = await sql`
    select date::text as date, summary from public.ft_coach_journal
    where date < ${today}::date order by date desc limit ${JOURNAL_DAYS_IN_CONTEXT}`;
  const days = journal.reverse().map((j) => `- ${j.date}: ${j.summary}`).join("\n");

  const empty = rows.length === 0;
  return `## Що ти знаєш про користувача (профіль)
${profile || "(поки майже нічого)"}
${empty ? "\nПрофіль порожній: у розмовах природно, по одному питанню, розпитуй про роботу, цілі, звички — і записуй через remember.\n" : ""}
## Щоденник останніх днів
${days || "(записів ще немає)"}
Старіші дні — search_journal (шукає й у підсумках тижнів і місяців), цифри за будь-який період — query_history.`;
}

export const memoryTools: BetaTool[] = [
  {
    name: "remember",
    description: "Дописати до профілю користувача важливий довгостроковий факт чи спостереження (не дрібниці дня — для них щоденник).",
    input_schema: {
      type: "object",
      properties: {
        section: { type: "string", enum: Object.keys(SECTIONS), description: sectionsHelp() },
        note: { type: "string", description: "Одне коротке речення" },
      },
      required: ["section", "note"],
      additionalProperties: false,
    },
  },
  {
    name: "rewrite_profile_section",
    description: "Повністю переписати розділ профілю: виправити застаріле, прибрати те, що користувач попросив забути, стиснути повтори. Порожній текст — очистити розділ.",
    input_schema: {
      type: "object",
      properties: {
        section: { type: "string", enum: Object.keys(SECTIONS), description: sectionsHelp() },
        content: { type: "string", description: "Новий текст розділу: короткі пункти «- …»" },
      },
      required: ["section", "content"],
      additionalProperties: false,
    },
  },
  {
    name: "search_journal",
    description: "Знайти в пам'яті минулі дні: за словами й за змістом (напр. «співбесіда», «коли я вигорав», «сварка з батьками»), " +
      "у щоденнику, підсумках тижнів/місяців і його повідомленнях у чаті; або все за період.",
    input_schema: {
      type: "object",
      properties: {
        query: { type: "string", description: "Слово чи фраза (необов'язково)" },
        from: { type: "string", description: "Дата від, YYYY-MM-DD (необов'язково)" },
        to: { type: "string", description: "Дата до, YYYY-MM-DD (необов'язково)" },
      },
      additionalProperties: false,
    },
  },
];

export const journalTool: BetaTool = {
  name: "write_journal",
  description: "Записати підсумок сьогоднішнього дня в щоденник (перезаписує запис за сьогодні).",
  input_schema: {
    type: "object",
    properties: {
      summary: {
        type: "string",
        description: "2–5 речень: що робив і скільки, що вийшло для цілей, що завадило, настрій чи важливі події з чату",
      },
    },
    required: ["summary"],
    additionalProperties: false,
  },
};

function sectionsHelp(): string {
  return Object.entries(SECTIONS).map(([k, v]) => `${k} — ${v}`).join("; ");
}

function section(input: Record<string, unknown>): string {
  const key = String(input.section ?? "");
  if (!(key in SECTIONS)) throw new Error(`Невідомий розділ: ${key}`);
  return key;
}

export async function executeMemoryTool(
  sql: Sql, name: string, input: Record<string, unknown>, today: string,
): Promise<string | null> {
  switch (name) {
    case "remember": {
      const key = section(input);
      const note = String(input.note ?? "").trim();
      if (!note) throw new Error("Порожня нотатка");
      const [row] = await sql`select content from public.ft_coach_profile where section = ${key}`;
      let content = `${String(row?.content ?? "").trim()}\n- ${note} (${today.slice(8, 10)}.${today.slice(5, 7)})`.trim();
      // Переповнений розділ втрачає найстаріші пункти; щотижнева переробка стискає їх раніше
      while (content.length > SECTION_MAX_CHARS && content.includes("\n")) content = content.slice(content.indexOf("\n") + 1);
      await upsertSection(sql, key, content);
      return "Запам'ятав.";
    }
    case "rewrite_profile_section": {
      const key = section(input);
      await upsertSection(sql, key, String(input.content ?? "").trim().slice(0, SECTION_MAX_CHARS));
      return "Розділ оновлено.";
    }
    case "search_journal": {
      const query = String(input.query ?? "").trim();
      const from = /^\d{4}-\d{2}-\d{2}$/.test(String(input.from)) ? String(input.from) : "1900-01-01";
      const to = /^\d{4}-\d{2}-\d{2}$/.test(String(input.to)) ? String(input.to) : "2999-12-31";
      // Кожне слово має зустрітися (у будь-якому порядку): «dota друзі» знайде «грав у Dota з друзями»
      const patterns = query.split(/\s+/).filter((w) => w).map((w) => `%${w}%`);
      const any = patterns.length > 0;
      const rows = await sql`
        select date::text as date, summary from public.ft_coach_journal
        where date between ${from}::date and ${to}::date
          and (not ${any}::boolean or summary ilike all(${sql.array(patterns.length ? patterns : ["%"])}::text[]))
        order by date desc limit 14`;
      // Підсумки тижнів, місяців і років (history.ts) — щоб знаходити й те, що було давно
      const periods = await sql`
        select period, start_date::text as date, summary from public.ft_coach_summaries
        where start_date <= ${to}::date and end_date >= ${from}::date
          and (not ${any}::boolean or summary ilike all(${sql.array(patterns.length ? patterns : ["%"])}::text[]))
        order by start_date desc limit 6`.catch(() => []);
      const lines = [
        ...rows.map((r) => `${r.date}: ${r.summary}`),
        ...periods.map((r) => `[${r.period} від ${r.date}] ${r.summary}`),
      ];
      // За змістом (semantic.ts): знаходить і те, що записано іншими словами, і його слова з чату
      try {
        const similar = (await semanticSearch(sql, query, from, to) ?? [])
          .filter((r) => !lines.some((l) => l.includes(r.text)));
        if (similar.length > 0) {
          lines.push("Схожі за змістом:");
          for (const r of similar) {
            lines.push(r.kind === "chat" ? `[він писав у чаті ${r.date}] ${r.text}` : r.kind === "journal" ? `${r.date}: ${r.text}` : `[${r.text}]`);
          }
        }
      } catch (e) {
        console.error("семантичний пошук", e);
      }
      return lines.length === 0 ? "Нічого не знайдено." : lines.join("\n");
    }
    case "write_journal": {
      const summary = String(input.summary ?? "").trim();
      if (!summary) throw new Error("Порожній запис");
      await sql`
        insert into public.ft_coach_journal (date, summary) values (${today}::date, ${summary})
        on conflict (date) do update set summary = excluded.summary, updated_at = now()`;
      return "Записано в щоденник.";
    }
    default:
      return null;
  }
}

async function upsertSection(sql: Sql, key: string, content: string) {
  await sql`
    insert into public.ft_coach_profile (section, content) values (${key}, ${content})
    on conflict (section) do update set content = excluded.content, updated_at = now()`;
}

export const CONSOLIDATE_TASK =
  "Щотижнева переробка пам'яті. Перечитай профіль, щоденник останніх днів і довгострокову картину (за потреби — search_journal, query_history). " +
  "Онови профіль через rewrite_profile_section: узагальни повторювані закономірності тижня, " +
  "прибери застаріле й дублікати, тримай кожен розділ коротким (до ~10 пунктів). " +
  "Усе, що стосується цілей, яких немає в поточному списку цілей, прибери. Користувачу нічого не надсилай.";

export const RECONCILE_TASK =
  "Користувач змінив цілі (поточний список — у розділі «Цілі користувача»). Перечитай профіль і через " +
  "rewrite_profile_section прибери або виправ усе, що спирається на цілі, яких у списку вже немає: " +
  "старі цілі, плани, звички й домовленості під них. Решту залиш як є; розділ, де нічого не змінилось, не переписуй. " +
  "Користувачу нічого не надсилай.";
