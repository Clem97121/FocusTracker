// Знімки екрана з ПК (вмикаються в налаштуваннях ПК, за замовчуванням вимкнено).
// Картинку ніде не зберігаємо надовго: у тіку модель описує її одним-двома реченнями,
// опис лишається на 7 днів, а сама картинка стирається одразу.

import type postgres from "npm:postgres@3.4.9";
import type {
  BetaMessage,
  MessageCreateParamsNonStreaming,
} from "npm:@anthropic-ai/sdk@0.128.0/resources/beta/messages/messages";

type Sql = ReturnType<typeof postgres>;
type Create = (p: MessageCreateParamsNonStreaming) => Promise<BetaMessage>;

// За один тік — не більше стількох описів (кожен — окремий запит до моделі)
const MAX_PER_TICK = 3;
// Не описані за цей час знімки вже не цікаві: стираємо картинку без опису
const STALE_MINUTES = 30;
const KEEP_DAYS = 7;

const INSTRUCTIONS =
  "Ти бачиш знімок екрана комп'ютера користувача. Опиши українською одним-двома короткими реченнями, " +
  "чим він зараз зайнятий: програма чи сайт, над чим саме працює або що дивиться/в що грає (назва гри, тема відео, " +
  "файл чи задача в коді, якщо видно). Не переписуй паролі, номери карток, суми на рахунках, адреси, телефони " +
  "й текст особистих повідомлень — лише загальна суть. Відповідай лише описом, без вступу.";

export async function ensureScreensSchema(sql: Sql) {
  await sql`
    create table if not exists public.ft_screenshots (
      id bigserial primary key,
      device_id uuid not null,
      taken_at timestamptz not null default now(),
      app text not null default '',
      title text not null default '',
      image text,
      description text
    )`;
}

// Описує нові знімки й прибирає старі. Повертає кількість описаних.
export async function describeScreens(sql: Sql, model: string, create: Create): Promise<number> {
  await sql`update public.ft_screenshots set image = null
            where image is not null and taken_at < now() - make_interval(mins => ${STALE_MINUTES})`;
  await sql`delete from public.ft_screenshots where taken_at < now() - make_interval(days => ${KEEP_DAYS})`;

  const pending = await sql<{ id: number; app: string; title: string; image: string }[]>`
    select id, app, title, image from public.ft_screenshots
    where image is not null order by taken_at desc limit ${MAX_PER_TICK}`;
  let described = 0;
  for (const shot of pending) {
    const photo = /^data:(image\/(?:jpeg|png|webp));base64,(.+)$/s.exec(shot.image);
    let description = "";
    try {
      if (photo) {
        const response = await create({
          model,
          max_tokens: 400,
          system: INSTRUCTIONS,
          messages: [{
            role: "user",
            content: [
              { type: "image", source: { type: "base64", media_type: photo[1] as "image/jpeg", data: photo[2] } },
              { type: "text", text: `Програма у фокусі: ${shot.app}. Заголовок вікна: ${shot.title}` },
            ],
          }],
          output_config: { effort: "low" },
        } as MessageCreateParamsNonStreaming);
        description = response.content.map((b) => b.type === "text" ? b.text : "").join(" ").trim();
        if (description) described++;
      }
    } finally {
      // Картинку стираємо навіть після помилки моделі, щоб вона не лежала в базі
      await sql`update public.ft_screenshots set image = null, description = ${description || null} where id = ${shot.id}`;
    }
  }
  return described;
}

// Блок контексту: що було на екранах за останню годину
export async function describeScreensRecent(sql: Sql, tz: string, names: Map<string, string>): Promise<string> {
  const rows = await sql`
    select device_id::text as device_id, taken_at, app, description from public.ft_screenshots
    where description is not null and taken_at > now() - interval '60 minutes'
    order by taken_at`;
  if (rows.length === 0) return "";
  const time = new Intl.DateTimeFormat("uk-UA", { timeZone: tz, hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  return "## Що було на екрані (знімки за останню годину, описані моделлю)\n" +
    rows.map((r) => `${time.format(new Date(r.taken_at))} ${names.get(r.device_id) ?? "?"} (${r.app}): ${r.description}`).join("\n") + "\n";
}
