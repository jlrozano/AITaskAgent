// Formato de los bloques de código al cerrarse (nunca durante el streaming: el texto aún no está completo y saltaría).
// Solo transformaciones ligeras y SIN pérdida: si hay la menor duda, el texto se deja tal cual.

const JSON_LANGS = new Set(["json", "jsonc", "json5", "geojson"]);
const XML_LANGS = new Set(["xml", "svg", "xsd", "xsl", "xslt", "wsdl", "rss", "atom", "plist", "xaml", "csproj"]);

/** Quita los espacios fuera de las cadenas (para comparar un JSON con su versión reescrita). */
function stripJsonWhitespace(s: string): string {
  let out = "";
  let inStr = false;
  for (let i = 0; i < s.length; i++) {
    const c = s[i]!;
    if (inStr) {
      out += c;
      if (c === "\\") out += s[++i] ?? "";
      else if (c === '"') inStr = false;
    } else if (c === '"') {
      inStr = true;
      out += c;
    } else if (!/\s/.test(c)) out += c;
  }
  return out;
}

/**
 * JSON con sangría de 2 espacios. Solo objetos y arrays que parsean y cuya reescritura conserva el texto exacto (sin contar los
 * espacios): un número que JSON.parse redondearía (enteros enormes, `1.50`), los escapes unicode o las claves repetidas lo dejan como está.
 */
export function prettyJson(code: string): string | null {
  const t = code.trim();
  if (!/^[[{]/.test(t)) return null;
  let value: unknown;
  try {
    value = JSON.parse(t);
  } catch {
    return null;
  }
  if (stripJsonWhitespace(t) !== JSON.stringify(value)) return null;
  const pretty = JSON.stringify(value, null, 2);
  return pretty === t ? null : pretty;
}

// Etiquetas, comentarios, CDATA, instrucciones, DOCTYPE y texto, sin perder un carácter (los atributos pueden llevar '>').
const XML_TOKEN = /<!--[\s\S]*?-->|<!\[CDATA\[[\s\S]*?\]\]>|<\?[\s\S]*?\?>|<![^>]*>|<\/?[A-Za-z_:][^>"']*(?:(?:"[^"]*"|'[^']*')[^>"']*)*>|[^<]+/g;

/**
 * Indenta un XML bien formado que llega en UNA línea. Solo añade saltos y sangría entre etiquetas; el contenido de texto
 * (`<a>texto</a>`) se queda en su línea y el contenido mixto (texto y elementos hermanos) hace que se devuelva tal cual.
 */
export function indentXml(code: string): string | null {
  const t = code.trim();
  if (!t.startsWith("<") || t.includes("\n")) return null;
  const tokens = t.match(XML_TOKEN);
  if (!tokens || tokens.join("") !== t || tokens.length < 3) return null;
  if (typeof DOMParser !== "undefined") {
    try {
      const doc = new DOMParser().parseFromString(t, "application/xml");
      if (doc.getElementsByTagName("parsererror").length) return null;
    } catch {
      return null;
    }
  }
  const kind = (s: string) =>
    s.startsWith("<!--") || s.startsWith("<?") || (s.startsWith("<!") && !s.startsWith("<![CDATA[")) ? "other"
    : s.startsWith("<![CDATA[") || !s.startsWith("<") ? "text"
    : s.startsWith("</") ? "close"
    : s.endsWith("/>") ? "self"
    : "open";
  const lines: string[] = [];
  let depth = 0;
  const pad = () => "  ".repeat(depth);
  for (let i = 0; i < tokens.length; i++) {
    const tok = tokens[i]!;
    const k = kind(tok);
    if (k === "text") {
      if (tok.trim() === "") continue;
      return null; // contenido mixto
    }
    if (k === "open") {
      const n1 = tokens[i + 1];
      const n2 = tokens[i + 2];
      if (n1 !== undefined && kind(n1) === "close") {
        lines.push(pad() + tok + n1);
        i += 1;
      } else if (n1 !== undefined && kind(n1) === "text" && n2 !== undefined && kind(n2) === "close") {
        lines.push(pad() + tok + n1 + n2);
        i += 2;
      } else {
        lines.push(pad() + tok);
        depth++;
      }
    } else if (k === "close") {
      depth--;
      if (depth < 0) return null;
      lines.push(pad() + tok);
    } else lines.push(pad() + tok);
  }
  if (depth !== 0) return null;
  const out = lines.join("\n");
  return out === t ? null : out;
}

export interface CodeFormatOptions {
  /** JSON con sangría (por defecto, sí). */
  prettyJson?: boolean;
  /** XML de una sola línea indentado (por defecto, sí). */
  prettyXml?: boolean;
}

/** El código tal como se muestra (y se copia) una vez cerrado el bloque. HTML, CSS y demás no se tocan. */
export function formatCode(code: string, language: string, opts: CodeFormatOptions = {}): string {
  const lang = language.toLowerCase();
  if (opts.prettyJson !== false && JSON_LANGS.has(lang)) return prettyJson(code) ?? code;
  if (opts.prettyXml !== false && XML_LANGS.has(lang)) return indentXml(code) ?? code;
  return code;
}
