// Contratos del editor de código (`CodeEditor`), independientes de CodeMirror: los consumidores (inspector, entorno, ejecución) solo ven
// estos tipos, y las fuentes de autocompletado y los diagnósticos son funciones puras sobre el texto y la posición del cursor.

/** Lenguaje del editor: resaltado, sangría, comentarios y comprobación de sintaxis. */
export type CodeLanguage = 'csharp' | 'javascript' | 'json' | 'yaml' | 'text';

/** Lenguajes que acepta el editor; cualquier otro texto (`x-editor: code:sql`) se edita como texto plano. */
export const CODE_LANGUAGES: readonly CodeLanguage[] = ['csharp', 'javascript', 'json', 'yaml', 'text'];

/** El lenguaje de un `x-editor: code:<lenguaje>` o del descriptor de un campo; lo desconocido es texto. */
export function toCodeLanguage(language: string | undefined | null): CodeLanguage {
  const normalized = (language ?? '').toLowerCase();
  if (normalized === 'cs' || normalized === 'c#') return 'csharp';
  if (normalized === 'js') return 'javascript';
  if (normalized === 'yml') return 'yaml';
  return (CODE_LANGUAGES as readonly string[]).includes(normalized) ? (normalized as CodeLanguage) : 'text';
}

/** Una propuesta de autocompletado. `type` usa los nombres de CodeMirror (icono): class, method, property, variable, keyword… */
export interface CodeCompletion {
  label: string;
  type?: string;
  /** Texto corto a la derecha (firma, tipo). */
  detail?: string;
  /** Documentación que se muestra junto a la lista (texto plano, admite saltos de línea). */
  info?: string;
  /** Texto que se inserta en lugar de `label`. */
  apply?: string;
  /** Plantilla con huecos `${nombre}` (sintaxis de snippets de CodeMirror) que se inserta en lugar de `label`. */
  snippet?: string;
  /** Orden relativo (-99…99); más alto = más arriba. */
  boost?: number;
}

/** Lo que una fuente de autocompletado sabe del editor en el momento de pedir propuestas. */
export interface CodeCompletionContext {
  text: string;
  /** Posición del cursor (desplazamiento en `text`). */
  pos: number;
  /** true = el usuario lo pidió (Ctrl+Espacio); false = mientras escribe. */
  explicit: boolean;
  /** Se aborta cuando el usuario sigue escribiendo y la petición ya no sirve. */
  signal?: AbortSignal;
}

export interface CodeCompletionResult {
  /** Inicio del texto que se sustituye (la palabra a medio escribir). */
  from: number;
  to?: number;
  options: CodeCompletion[];
  /** Mientras lo escrito desde `from` cumpla esta expresión se reutiliza la lista sin volver a pedirla. */
  validFor?: RegExp;
  /** false = la fuente ya filtró y ordenó (CodeMirror no vuelve a filtrar con el texto de `from` a `to`). */
  filter?: boolean;
}

export type CodeCompletionSource = (context: CodeCompletionContext) => CodeCompletionResult | null | Promise<CodeCompletionResult | null>;

/** Un problema que se marca en el texto. Líneas y columnas desde 1; sin columna = la línea entera. */
export interface CodeDiagnostic {
  line: number;
  column?: number;
  endLine?: number;
  endColumn?: number;
  severity: 'error' | 'warning' | 'info';
  message: string;
}

/** Un problema ya situado por desplazamientos (lo que producen las comprobaciones locales de JSON y YAML). */
export interface CodeRangeDiagnostic {
  from: number;
  to: number;
  severity: 'error' | 'warning' | 'info';
  message: string;
}

/** Desplazamiento del principio de la línea `line` (desde 1) más `column - 1`, recortado al texto. */
export function offsetOf(text: string, line: number, column = 1): number {
  let offset = 0;
  for (let current = 1; current < line; current++) {
    const next = text.indexOf('\n', offset);
    if (next < 0) return text.length;
    offset = next + 1;
  }
  const end = text.indexOf('\n', offset);
  const lineEnd = end < 0 ? text.length : end;
  return Math.min(offset + Math.max(column - 1, 0), lineEnd);
}

/** Pasa un diagnóstico por líneas a desplazamientos: sin columna marca la línea entera; sin fin, hasta el final de la palabra o de la línea. */
export function toRange(text: string, d: CodeDiagnostic): CodeRangeDiagnostic {
  const lineStart = offsetOf(text, d.line, 1);
  const end = text.indexOf('\n', lineStart);
  const lineEnd = end < 0 ? text.length : end;
  const from = d.column === undefined ? lineStart : offsetOf(text, d.line, d.column);
  let to: number;
  if (d.endLine !== undefined) to = offsetOf(text, d.endLine, d.endColumn ?? Number.MAX_SAFE_INTEGER);
  else if (d.column === undefined) to = lineEnd;
  else {
    const word = /^[\w$@.]+/.exec(text.slice(from, lineEnd));
    to = word ? from + word[0].length : Math.min(from + 1, lineEnd);
  }
  return { from, to: Math.max(from, to), severity: d.severity, message: d.message };
}
