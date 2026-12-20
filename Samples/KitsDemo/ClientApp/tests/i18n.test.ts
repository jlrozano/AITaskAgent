// The demo's own i18n (src/i18n/index.ts): interpolation, plurals, the language of the browser and its persistence, and
// the formats of numbers and times. The parity of the two dictionaries is the typecheck's job (es.ts is typed with the
// shape of en.ts); here, that every key resolves to a text in both languages.
import { test } from "node:test";
import assert from "node:assert/strict";
import { LANG_KEY, detectLang, formatDuration, formatNumber, formatSize, fromNavigator, getLang, interpolate, loadLang, onLangChange, saveLang, setLang, t, translate, type Key, type LangStorage } from "../src/i18n/index.ts";
import { en } from "../src/i18n/en.ts";
import { es } from "../src/i18n/es.ts";

const memory = (initial: Record<string, string> = {}): LangStorage & { data: Map<string, string> } => {
  const data = new Map(Object.entries(initial));
  return { data, getItem: (k) => data.get(k) ?? null, setItem: (k, v) => void data.set(k, v) };
};

test("{name} is replaced by its param; an unknown name and a missing param stay as they are", () => {
  assert.equal(interpolate("Show {title}", { title: "Flow" }), "Show Flow");
  assert.equal(interpolate("{a} and {b}", { a: 1 }), "1 and {b}");
  assert.equal(interpolate("{n} active agents"), "{n} active agents");
  assert.equal(translate("en", "wb.show", { title: "Flow" }), "Show Flow");
  assert.equal(translate("es", "wb.show", { title: "Flujo" }), "Mostrar Flujo");
});

test("plurals follow the count in each language, and {count} is the number", () => {
  assert.equal(translate("en", "panel.activations", { count: 1 }), "1 activation");
  assert.equal(translate("en", "panel.activations", { count: 3 }), "3 activations");
  assert.equal(translate("en", "panel.activations", { count: 0 }), "0 activations");
  assert.equal(translate("es", "panel.activations", { count: 1 }), "1 activación");
  assert.equal(translate("es", "panel.activations", { count: 2 }), "2 activaciones");
  // Spanish has a "many" category for big round numbers: it reads like the plural.
  assert.equal(translate("es", "panel.calls", { count: 1_000_000 }), "1000000 llamadas");
  assert.equal(translate("es", "agents.hint.waitingQuestions", { count: 1 }), "Una pregunta espera tu respuesta.");
  assert.equal(translate("es", "agents.hint.waitingQuestions", { count: 4 }), "4 preguntas esperan tu respuesta.");
  assert.equal(translate("en", "agents.hint.waitingQuestions", { count: 4 }), "4 questions are waiting for your answer.");
});

test("every key gives a non-empty text in both languages, with the same params", () => {
  const params = (s: string) => [...s.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort();
  for (const key of Object.keys(en) as Key[]) {
    for (const count of [1, 5]) {
      const english = translate("en", key, { count });
      const spanish = translate("es", key, { count });
      assert.ok(english.length > 0 && spanish.length > 0, key);
      const raw = (msg: unknown) => (typeof msg === "string" ? msg : (msg as Record<string, string>)[count === 1 ? "one" : "other"]!);
      assert.deepEqual(params(raw(es[key])).filter((p) => p !== "count"), params(raw(en[key])).filter((p) => p !== "count"), `params of ${key}`);
    }
  }
});

test("the browser's language: any es* is Spanish, anything else (or nothing) is English", () => {
  assert.equal(fromNavigator("es"), "es");
  assert.equal(fromNavigator("es-ES"), "es");
  assert.equal(fromNavigator("ES-mx"), "es");
  assert.equal(fromNavigator("en-GB"), "en");
  assert.equal(fromNavigator("fr-FR"), "en");
  assert.equal(fromNavigator("eu"), "en");
  assert.equal(fromNavigator(undefined), "en");
  assert.equal(fromNavigator(""), "en");
});

test("a saved choice wins over the browser's language; an invalid one is ignored", () => {
  assert.equal(detectLang("en", "es-ES"), "en");
  assert.equal(detectLang("es", "en-US"), "es");
  assert.equal(detectLang("de", "es-ES"), "es");
  assert.equal(detectLang(null, "fr"), "en");
});

test("the choice is persisted under its key and read back; a failing storage falls back to the browser", () => {
  const storage = memory();
  assert.equal(loadLang(storage, "es-AR"), "es");
  saveLang(storage, "en");
  assert.equal(storage.data.get(LANG_KEY), "en");
  assert.equal(loadLang(storage, "es-AR"), "en");
  const broken: LangStorage = { getItem: () => { throw new Error("denied"); }, setItem: () => { throw new Error("denied"); } };
  assert.equal(loadLang(broken, "es"), "es");
  assert.doesNotThrow(() => saveLang(broken, "es"));
  assert.equal(loadLang(null, "en"), "en");
});

test("setLang changes the language of the page for `t` and tells its listeners, once per change", () => {
  const seen: string[] = [];
  const off = onLangChange((lang) => seen.push(lang));
  setLang("es");
  assert.equal(getLang(), "es");
  assert.equal(t("app.tab.config"), "Configuración");
  setLang("es");
  setLang("en");
  assert.equal(t("app.tab.config"), "Configuration");
  off();
  setLang("es");
  assert.deepEqual(seen, ["es", "en"]);
  setLang("en");
});

test("numbers, sizes and times use the separators of the language", () => {
  assert.equal(formatNumber(12345, "en"), "12,345");
  assert.equal(formatNumber(12345, "es"), "12.345");
  assert.equal(formatSize(1536, "en"), "1.5 KB");
  assert.equal(formatSize(1536, "es"), "1,5 KB");
  assert.equal(formatSize(512, "es"), "512 B");
  assert.equal(formatDuration(850, "en"), "850 ms");
  assert.equal(formatDuration(4210, "en"), "4.2 s");
  assert.equal(formatDuration(4210, "es"), "4,2 s");
  assert.equal(formatDuration(125_000, "es"), "2 min 05 s");
});
