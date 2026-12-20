// The language in React: a provider that owns it (detected, persisted, mirrored on <html lang>) and `useT()`.
import { Fragment, createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from "react";
import { LOCALES, getLang, loadLang, saveLang, setLang as setPageLang, template, translate, type Key, type Lang, type Translate } from "./index.ts";

export interface I18n {
  lang: Lang;
  /** The `Intl` locale of `lang`. */
  locale: string;
  t: Translate;
  /** Like `t`, but a param may be a React node (a `<code>`, a link): the text is split around each `{name}`. */
  rich: (key: Key, params?: Record<string, ReactNode>) => ReactNode;
  setLang: (lang: Lang) => void;
}

const storage = (): Storage | null => {
  try {
    return window.localStorage;
  } catch {
    return null;
  }
};

/** `{name}` of `text` replaced by React nodes. */
export function richText(text: string, params: Record<string, ReactNode> = {}): ReactNode {
  const parts = text.split(/(\{\w+\})/g);
  return parts.map((part, i) => {
    const m = /^\{(\w+)\}$/.exec(part);
    return <Fragment key={i}>{m && m[1]! in params ? params[m[1]!] : part}</Fragment>;
  });
}

function make(lang: Lang, setLang: (lang: Lang) => void): I18n {
  const t: Translate = (key, params) => translate(lang, key, params);
  return {
    lang,
    locale: LOCALES[lang],
    t,
    rich: (key, params) => {
      const count = params && typeof params.count === "number" ? { count: params.count } : undefined;
      return richText(template(lang, key, count), params);
    },
    setLang,
  };
}

const I18nContext = createContext<I18n>(make(getLang(), () => {}));

/** The language of the page: what was chosen before, else the browser's (es* → Spanish, anything else → English). */
export function I18nProvider({ children }: { children: ReactNode }) {
  const [lang, setLangState] = useState<Lang>(() => {
    const initial = loadLang(storage(), navigator.language);
    setPageLang(initial);
    return initial;
  });
  const setLang = useCallback((next: Lang) => {
    setPageLang(next);
    saveLang(storage(), next);
    setLangState(next);
  }, []);
  useEffect(() => {
    document.documentElement.lang = lang;
  }, [lang]);
  const value = useMemo(() => make(lang, setLang), [lang, setLang]);
  return <I18nContext.Provider value={value}>{children}</I18nContext.Provider>;
}

export const useT = (): I18n => useContext(I18nContext);
