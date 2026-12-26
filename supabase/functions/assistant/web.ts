// Пошук в інтернеті для відповідей у чаті: ціни, новини, погода, розклади — усе, що змінюється.
// Окремий запит до Gemini з Google Search grounding (безкоштовний ліміт ключа GEMINI_API_KEY),
// тому працює однаково, яку б модель не вибрано для Коуча (Gemini чи Claude): на Gemini 2.5
// пошук не можна поєднати з викликами функцій в одному запиті.

import type { BetaTool } from "npm:@anthropic-ai/sdk@0.128.0/resources/beta/messages/messages";

const API_ROOT = "https://generativelanguage.googleapis.com/v1beta/models";
// Перша — основна; друга — запасна, якщо вичерпано ліміт першої
const SEARCH_MODELS = ["gemini-2.5-flash", "gemini-2.5-flash-lite"];
const MAX_SOURCES = 6;

export const webTools: BetaTool[] = [{
  name: "web_search",
  description: "Пошукати в інтернеті (Google) свіжу інформацію: ціни, курси валют, новини, погоду, розклади, " +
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

export async function executeWebTool(name: string, input: Record<string, unknown>, today: string): Promise<string | null> {
  if (name !== "web_search") return null;
  const query = String(input.query ?? "").trim();
  if (!query) throw new Error("Порожній запит.");
  const key = Deno.env.get("GEMINI_API_KEY");
  if (!key) throw new Error("Пошук недоступний: не задано секрет GEMINI_API_KEY у Supabase.");

  let lastError = "";
  for (const model of SEARCH_MODELS) {
    const response = await fetch(`${API_ROOT}/${model}:generateContent`, {
      method: "POST",
      headers: { "content-type": "application/json", "x-goog-api-key": key },
      body: JSON.stringify({
        systemInstruction: {
          parts: [{
            text: `Сьогодні ${today}. Знайди в Google відповідь на запит і стисло (до 10 речень) виклади факти ` +
              "з цифрами, датами й валютою. Якщо дані розходяться — дай діапазон. Нічого не вигадуй.",
          }],
        },
        contents: [{ role: "user", parts: [{ text: query }] }],
        tools: [{ google_search: {} }],
        // Міркування з'їдають ліміт виводу й лишають порожню відповідь — для пошуку вони не потрібні
        generationConfig: { maxOutputTokens: 2048, thinkingConfig: { thinkingBudget: 0 } },
      }),
    });
    if (!response.ok) {
      lastError = `${response.status}: ${(await response.text()).slice(0, 300)}`;
      console.error(`web_search ${model} ${lastError}`);
      // 400/403/404 у однієї моделі (вимкнена, немає безкоштовного пошуку) — пробуємо наступну
      continue;
    }
    const body = await response.json();
    const text = format(body);
    if (text) return text;
    lastError = `порожня відповідь, finishReason ${body.candidates?.[0]?.finishReason ?? body.promptFeedback?.blockReason ?? "?"}`;
    console.error(`web_search ${model} ${lastError}`);
  }
  throw new Error(`Пошук не вдався: ${lastError}. Перекажи користувачу коротко цю причину дослівно і відповідай з пам'яті, позначивши це.`);
}

// deno-lint-ignore no-explicit-any
function format(body: any): string {
  const candidate = body.candidates?.[0];
  const text = (candidate?.content?.parts ?? [])
    // deno-lint-ignore no-explicit-any
    .filter((p: any) => !p.thought && typeof p.text === "string")
    // deno-lint-ignore no-explicit-any
    .map((p: any) => p.text).join("").trim();
  if (!text) return "";

  const seen = new Set<string>();
  const sources: string[] = [];
  for (const chunk of candidate?.groundingMetadata?.groundingChunks ?? []) {
    const title = String(chunk.web?.title ?? "").trim();
    if (!title || seen.has(title)) continue;
    seen.add(title);
    sources.push(title);
    if (sources.length >= MAX_SOURCES) break;
  }
  return sources.length ? `${text}\n\nДжерела: ${sources.join(", ")}` : text;
}
