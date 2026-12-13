// Ескалація, коли Коуча ігнорують. Раніше все вирішувала модель, і на практиці вона роками
// писала м'які нагадування, а до фокус-режиму так і не доходила (особливо Gemini на низьких міркуваннях).
// Тепер рівень ескалації рахується тут, у коді, з фактів: скільки втручань поспіль лишились
// без відповіді і чи користувач досі в непродуктивних програмах.

import type postgres from "npm:postgres@3.4.9";

type Sql = ReturnType<typeof postgres>;

const UNPRODUCTIVE = "Непродуктивні";
const PRODUCTIVE = "Продуктивні";
// Скільки годин назад шукаємо незважені нагадування
const IGNORE_WINDOW_HOURS = 3;
// Після стількох нагадувань без відповіді — push на всі пристрої
export const PUSH_EVERYWHERE_AFTER = 2;
// Після стількох — фокус-режим без питань (якщо його дозволено і користувач досі відволікається)
export const FORCE_FOCUS_AFTER = 2;
export const FORCED_FOCUS_MINUTES = 45;

export interface Escalation {
  // Нагадувань і питань Коуча (nudge/ask; план дня відповіді не вимагає) поспіль без відповіді користувача
  ignored: number;
  lastIgnoredAt: Date | null;
  // Хвилини за останні 60 хв за категоріями програм
  productive60: number;
  unproductive60: number;
  // Непродуктивні хвилини за останні 20 хв
  unproductive20: number;
  // Непродуктивні програми останньої години (ідентифікатори), від найдовшої
  distractingApps: string[];
  foregroundDistracting: boolean;
}

export async function measureEscalation(sql: Sql, foregroundApp: string | null): Promise<Escalation> {
  // Відлік — з останньої репліки користувача або останнього фокус-режиму (після нього рахуємо заново)
  const [row] = await sql`
    with since as (
      select greatest(
        now() - make_interval(hours => ${IGNORE_WINDOW_HOURS}),
        (select max(created_at) from public.ft_assistant_messages where role = 'user'),
        (select max(created_at) from public.ft_assistant_messages where role = 'assistant' and kind = 'focus')
      ) as at
    )
    select count(*)::int as ignored, max(created_at) as last_at
    from public.ft_assistant_messages, since
    where role = 'assistant' and kind in ('nudge', 'ask') and created_at > since.at`;

  // Хвилини кожної програми, обрізані до вікна; категорії — зі спільних налаштувань програм
  const apps = await sql`
    select a.app, coalesce(p.category, '') as category,
      sum(greatest(0, extract(epoch from least(now(), a.at + make_interval(secs => a.seconds))
        - greatest(a.at, now() - interval '60 minutes')))) / 60 as m60,
      sum(greatest(0, extract(epoch from least(now(), a.at + make_interval(secs => a.seconds))
        - greatest(a.at, now() - interval '20 minutes')))) / 60 as m20
    from public.ft_recent_activity a left join public.ft_programs p on lower(p.identifier) = lower(a.app)
    where a.at + make_interval(secs => a.seconds) >= now() - interval '60 minutes'
    group by a.app, p.category`;

  let productive60 = 0, unproductive60 = 0, unproductive20 = 0;
  const distracting: { app: string; minutes: number }[] = [];
  const distractingSet = new Set<string>();
  for (const a of apps) {
    const m60 = Number(a.m60), m20 = Number(a.m20);
    if (a.category === PRODUCTIVE) productive60 += m60;
    if (a.category === UNPRODUCTIVE) {
      unproductive60 += m60;
      unproductive20 += m20;
      distractingSet.add(String(a.app).toLowerCase());
      if (m60 >= 2 && String(a.app).toLowerCase() !== "focustracker.app") distracting.push({ app: a.app, minutes: m60 });
    }
  }
  distracting.sort((x, y) => y.minutes - x.minutes);

  return {
    ignored: Number(row?.ignored ?? 0),
    lastIgnoredAt: row?.last_at ? new Date(row.last_at) : null,
    productive60: Math.round(productive60),
    unproductive60: Math.round(unproductive60),
    unproductive20: Math.round(unproductive20),
    distractingApps: distracting.map((d) => d.app),
    foregroundDistracting: !!foregroundApp && distractingSet.has(foregroundApp.toLowerCase()),
  };
}

// Він справді досі відволікається, а не працює паралельно з грою (чекає Claude чи деплой)
export function stillDistracted(e: Escalation): boolean {
  return e.unproductive20 >= 10 && e.foregroundDistracting && e.productive60 < 15 && e.distractingApps.length > 0;
}

export function describeEscalation(e: Escalation, hhmm: (d: Date) => string): string {
  const lines = [
    `Останні 60 хв: продуктивні програми ${e.productive60} хв, непродуктивні ${e.unproductive60} хв ` +
    `(з них за останні 20 хв — ${e.unproductive20} хв).`,
  ];
  if (e.distractingApps.length > 0) lines.push(`Непродуктивні програми години: ${e.distractingApps.join(", ")}.`);
  lines.push(e.ignored === 0
    ? "Твоїх нагадувань без відповіді немає."
    : `Твоїх нагадувань поспіль без відповіді: ${e.ignored} (останнє о ${hhmm(e.lastIgnoredAt!)}). ` +
      "Відповіді в чаті на них не було.");
  return lines.join("\n");
}
