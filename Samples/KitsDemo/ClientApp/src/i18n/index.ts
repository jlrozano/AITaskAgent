// The demo's own i18n: two dictionaries with the same keys (en.ts is the reference; es.ts must have every key of it with
// the same shape, or the typecheck fails), `{name}` interpolation and plurals by Intl.PluralRules. No React here, so the
// pure modules (the reducer of the agents tab, the plan graph) and the node tests use it too; the provider and the hook
// are in react.tsx. The server learns the language from the `Accept-Language` header the client sends (see api.ts).
import { en } from "./en.ts";
import { es } from "./es.ts";

export type Lang = "en" | "es";
export const LANGS: readonly Lang[] = ["en", "es"];

/** A text with plural forms: `{count}` is replaced by the number. `zero`, when there is one, wins for 0. */
export interface Plural {
  zero?: string;
  one: string;
  other: string;
}
export type Msg = string | Plural;

/** The shape every dictionary must have: the keys of the English one, a text where it has a text, plural forms where it has them. */
export type Dictionary = { [K in keyof typeof en]: (typeof en)[K] extends string ? string : Plural };
export type Key = keyof typeof en;
export type Params = Record<string, string | number>;

const dictionaries: Record<Lang, Dictionary> = { en, es };

/** The locale of `Intl` for each language of the UI. */
export const LOCALES: Record<Lang, string> = { en: "en-US", es: "es-ES" };

const pluralRules = new Map<Lang, Intl.PluralRules>();
function pluralOf(lang: Lang, n: number): "one" | "other" {
  let rules = pluralRules.get(lang);
  if (!rules) pluralRules.set(lang, (rules = new Intl.PluralRules(LOCALES[lang])));
  // Spanish has a "many" category for big round numbers (1 000 000): it reads like "other".
  return rules.select(n) === "one" ? "one" : "other";
}

/** `{name}` of `template` replaced by `params.name`; an unknown name is left as it is. */
export function interpolate(template: string, params?: Params): string {
  if (!params) return template;
  return template.replace(/\{(\w+)\}/g, (whole, name: string) => (name in params ? String(params[name]) : whole));
}

/** The template of `key` in `lang` (the plural form for `params.count` when it has forms), before interpolation. */
export function template(lang: Lang, key: Key, params?: Params): string {
  const msg: Msg = dictionaries[lang][key];
  if (typeof msg === "string") return msg;
  const count = Number(params?.count ?? 0);
  if (count === 0 && msg.zero !== undefined) return msg.zero;
  return msg[pluralOf(lang, count)];
}

/** The text of `key` in `lang`. */
export function translate(lang: Lang, key: Key, params?: Params): string {
  return interpolate(template(lang, key, params), params);
}

export type Translate = (key: Key, params?: Params) => string;

// ---------------------------------------------------------------- the language of the page

let current: Lang = "en";
const listeners = new Set<(lang: Lang) => void>();

/** The language of the page now: the reducer and the other pure modules write their texts in it. */
export const getLang = (): Lang => current;

/** Changes the language of the page (the provider calls it); the texts already written by the reducer keep theirs. */
export function setLang(lang: Lang): void {
  if (lang === current) return;
  current = lang;
  for (const listener of listeners) listener(lang);
}

export function onLangChange(listener: (lang: Lang) => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** `translate` in the language of the page now. */
export const t: Translate = (key, params) => translate(current, key, params);

// ---------------------------------------------------------------- detection and persistence

export const LANG_KEY = "kitsdemo.lang";

export const isLang = (x: unknown): x is Lang => x === "en" || x === "es";

/** The language of a browser: Spanish for any `es*`, English for anything else. */
export function fromNavigator(language: string | null | undefined): Lang {
  return typeof language === "string" && language.toLowerCase().startsWith("es") ? "es" : "en";
}

/** What the user chose before (`stored`), else the browser's language. */
export function detectLang(stored: string | null | undefined, navigatorLanguage: string | null | undefined): Lang {
  return isLang(stored) ? stored : fromNavigator(navigatorLanguage);
}

/** The subset of `Storage` the language needs (a test passes a Map-backed one). */
export interface LangStorage {
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
}

export function loadLang(storage: LangStorage | null, navigatorLanguage: string | null | undefined): Lang {
  let stored: string | null = null;
  try {
    stored = storage?.getItem(LANG_KEY) ?? null;
  } catch {
    // storage unavailable: the browser's language
  }
  return detectLang(stored, navigatorLanguage);
}

export function saveLang(storage: LangStorage | null, lang: Lang): void {
  try {
    storage?.setItem(LANG_KEY, lang);
  } catch {
    // storage unavailable: the choice lasts this page only
  }
}

// ---------------------------------------------------------------- numbers and times

const numberFormats = new Map<string, Intl.NumberFormat>();
function numberFormat(lang: Lang, maximumFractionDigits: number, minimumFractionDigits = 0): Intl.NumberFormat {
  const id = `${lang}|${maximumFractionDigits}|${minimumFractionDigits}`;
  let f = numberFormats.get(id);
  if (!f) numberFormats.set(id, (f = new Intl.NumberFormat(LOCALES[lang], { maximumFractionDigits, minimumFractionDigits })));
  return f;
}

/** A number with the separators of `lang` (`maximumFractionDigits` 0 by default). */
export function formatNumber(n: number, lang: Lang = current, maximumFractionDigits = 0): string {
  return numberFormat(lang, maximumFractionDigits).format(n);
}

/** A size in bytes: B, KB, MB with one decimal at most. */
export function formatSize(bytes: number, lang: Lang = current): string {
  const f = numberFormat(lang, 1);
  if (bytes < 1024) return `${f.format(bytes)} B`;
  if (bytes < 1024 * 1024) return `${f.format(bytes / 1024)} KB`;
  return `${f.format(bytes / (1024 * 1024))} MB`;
}

/** An elapsed time: «850 ms», «4.2 s» / «4,2 s», «2 min 05 s». */
export function formatDuration(ms: number, lang: Lang = current): string {
  const v = Math.max(0, ms);
  if (v < 1000) return `${Math.round(v)} ms`;
  if (v < 60_000) return `${numberFormat(lang, 1, 1).format(v / 1000)} s`;
  const s = Math.floor(v / 1000);
  return `${Math.floor(s / 60)} min ${String(s % 60).padStart(2, "0")} s`;
}
