// Пошук в інтернеті для відповідей у чаті: ціни, новини, погода, розклади — усе, що змінюється.
// Google Search grounding у Gemini API більше не безкоштовний (а моделі 2.5 вимкнено), тому шукаємо
// через Tavily: без ключа працює режим keyless (безкоштовно, з обмеженням частоти);
// необов'язковий секрет TAVILY_API_KEY (безкоштовно 1000 запитів на місяць) знімає це обмеження.
// Працює однаково, яку б модель не вибрано для Коуча.

import type { BetaTool } from "npm:@anthropic-ai/sdk@0.128.0/resources/beta/messages/messages";

const SEARCH_URL = "https://api.tavily.com/search";
const MAX_RESULTS = 5;
const SNIPPET_CHARS = 400;

export const webTools: BetaTool[] = [{
  name: "web_search",
  description: "Пошукати в інтернеті свіжу інформацію: ціни, курси валют, новини, погоду, розклади, " +
    "години роботи, вакансії, факти, що могли змінитися. Для таких питань завжди шукай, а не відповідай з пам'яті. " +
    "Повертає стислу відповідь і джерела; у відповіді користувачу коротко назви джерело.",
  input_schema: {
    type: "object",
    properties: {
      query: { type: "string", description: "Що шукати, повним питанням (можна англійською, якщо так знайдеться краще)" },
    },
    required: ["query"],
    additionalProperties: false,
  },
}];

export async function executeWebTool(name: string, input: Record<string, unknown>, _today: string): Promise<string | null> {
  if (name !== "web_search") return null;
  const query = String(input.query ?? "").trim();
  if (!query) throw new Error("Порожній запит.");

  const key = Deno.env.get("TAVILY_API_KEY")?.trim();
  const response = await fetch(SEARCH_URL, {
    method: "POST",
    headers: {
      "content-type": "application/json",
      ...(key ? { authorization: `Bearer ${key}` } : { "x-tavily-access-mode": "keyless" }),
    },
    body: JSON.stringify({ query, search_depth: "basic", include_answer: "basic", max_results: MAX_RESULTS }),
    signal: AbortSignal.timeout(20_000),
  });
  if (!response.ok) {
    const error = `${response.status}: ${(await response.text()).slice(0, 300)}`;
    console.error(`web_search ${error}`);
    throw new Error(`Пошук не вдався: ${error}. Перекажи користувачу коротко цю причину і відповідай з пам'яті, позначивши це.`);
  }
  return format(await response.json());
}

// deno-lint-ignore no-explicit-any
function format(body: any): string {
  const lines: string[] = [];
  const answer = String(body.answer ?? "").trim();
  if (answer) lines.push(`Коротко: ${answer}`, "");
  for (const r of (body.results ?? []).slice(0, MAX_RESULTS)) {
    const host = (() => { try { return new URL(r.url).hostname.replace(/^www\./, ""); } catch { return ""; } })();
    const snippet = String(r.content ?? "").replace(/\s+/g, " ").trim().slice(0, SNIPPET_CHARS);
    lines.push(`• ${String(r.title ?? "").trim()} (${host}): ${snippet}`);
  }
  return lines.length ? lines.join("\n") : "Нічого не знайдено.";
}
