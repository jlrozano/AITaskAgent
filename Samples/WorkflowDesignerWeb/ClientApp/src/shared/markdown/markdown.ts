// Markdown mínimo y seguro para la ayuda de hooks y validadores (WorkflowDesigner.Core/Help/*.md): títulos, párrafos, listas (anidadas por
// sangría), bloques de código con lenguaje, citas, tablas, regla horizontal y, en línea, código, negrita, cursiva y enlaces. No hay HTML:
// cualquier `<etiqueta>` es texto (React lo escapa al pintar), y un enlace solo lo es si su destino es http(s), mailto o un ancla (`#…`).
// Puro (sin React) para poder probarlo aparte; lo pinta ./MarkdownView.tsx, que se carga perezosamente.

export type Inline =
  | { t: 'text'; v: string }
  | { t: 'code'; v: string }
  | { t: 'strong'; c: Inline[] }
  | { t: 'em'; c: Inline[] }
  | { t: 'link'; href: string | null; c: Inline[] };

export type Align = 'left' | 'center' | 'right' | null;

export type Block =
  | { t: 'h'; level: number; c: Inline[] }
  | { t: 'p'; c: Inline[] }
  | { t: 'list'; ordered: boolean; start: number; items: Block[][] }
  | { t: 'code'; lang: string; v: string }
  | { t: 'quote'; c: Block[] }
  | { t: 'table'; head: Inline[][]; align: Align[]; rows: Inline[][][] }
  | { t: 'hr' };

/** El destino de un enlace si es seguro (http, https, mailto o un ancla de la página); null en cualquier otro caso (`javascript:`, `data:`…). */
export function safeHref(href: string): string | null {
  const trimmed = href.trim();
  if (/^#[\w\-.:]*$/.test(trimmed)) return trimmed;
  return /^(https?:\/\/|mailto:)[^\s<>"'`]+$/i.test(trimmed) ? trimmed : null;
}

const FENCE = /^(\s{0,3})(`{3,}|~{3,})\s*([\w#+.-]*)\s*$/;
const HEADING = /^\s{0,3}(#{1,6})\s+(.*?)\s*#*\s*$/;
const HR = /^\s{0,3}([-*_])(\s*\1){2,}\s*$/;
const BULLET = /^(\s*)([-*+])\s+(.*)$/;
const ORDERED = /^(\s*)(\d{1,9})[.)]\s+(.*)$/;
const QUOTE = /^\s{0,3}>\s?(.*)$/;
const TABLE_SEPARATOR = /^\s*\|?\s*:?-{1,}:?\s*(\|\s*:?-{1,}:?\s*)*\|?\s*$/;

const isBlank = (line: string) => line.trim() === '';

/** Celdas de una fila de tabla `| a | b |` (las `\|` escapadas no parten). */
function cells(line: string): string[] {
  let text = line.trim();
  if (text.startsWith('|')) text = text.slice(1);
  if (text.endsWith('|') && !text.endsWith('\\|')) text = text.slice(0, -1);
  const out: string[] = [];
  let current = '';
  for (let i = 0; i < text.length; i++) {
    const c = text[i]!;
    if (c === '\\' && text[i + 1] === '|') {
      current += '|';
      i++;
    } else if (c === '|') {
      out.push(current.trim());
      current = '';
    } else current += c;
  }
  out.push(current.trim());
  return out;
}

function alignOf(cell: string): Align {
  const c = cell.trim();
  const left = c.startsWith(':');
  const right = c.endsWith(':');
  return left && right ? 'center' : right ? 'right' : left ? 'left' : null;
}

/** Bloques de un texto Markdown. */
export function parseMarkdown(source: string): Block[] {
  const lines = source.replace(/\r\n?/g, '\n').split('\n');
  const blocks: Block[] = [];
  let i = 0;
  const startsBlock = (line: string, next: string | undefined) =>
    FENCE.test(line) || HEADING.test(line) || HR.test(line) || BULLET.test(line) || ORDERED.test(line) || QUOTE.test(line) || (line.includes('|') && next !== undefined && TABLE_SEPARATOR.test(next));

  while (i < lines.length) {
    const line = lines[i]!;
    if (isBlank(line)) {
      i++;
      continue;
    }

    const fence = FENCE.exec(line);
    if (fence) {
      const marker = fence[2]!;
      const body: string[] = [];
      i++;
      while (i < lines.length && !new RegExp(`^\\s{0,3}${marker[0] === '`' ? '`' : '~'}{${marker.length},}\\s*$`).test(lines[i]!)) body.push(lines[i++]!);
      i++; // la valla de cierre (o el final)
      blocks.push({ t: 'code', lang: fence[3] ?? '', v: body.join('\n') });
      continue;
    }

    const heading = HEADING.exec(line);
    if (heading) {
      blocks.push({ t: 'h', level: heading[1]!.length, c: parseInline(heading[2]!) });
      i++;
      continue;
    }

    if (HR.test(line)) {
      blocks.push({ t: 'hr' });
      i++;
      continue;
    }

    if (QUOTE.test(line)) {
      const body: string[] = [];
      while (i < lines.length && !isBlank(lines[i]!) && QUOTE.test(lines[i]!)) body.push(QUOTE.exec(lines[i++]!)![1]!);
      blocks.push({ t: 'quote', c: parseMarkdown(body.join('\n')) });
      continue;
    }

    if (line.includes('|') && i + 1 < lines.length && TABLE_SEPARATOR.test(lines[i + 1]!)) {
      const head = cells(line);
      const align = cells(lines[i + 1]!).map(alignOf);
      i += 2;
      const rows: Inline[][][] = [];
      while (i < lines.length && !isBlank(lines[i]!) && lines[i]!.includes('|')) {
        const row = cells(lines[i++]!);
        rows.push(head.map((_, k) => parseInline(row[k] ?? '')));
      }
      blocks.push({ t: 'table', head: head.map(parseInline), align: head.map((_, k) => align[k] ?? null), rows });
      continue;
    }

    const bullet = BULLET.exec(line);
    const ordered = bullet ? null : ORDERED.exec(line);
    if (bullet || ordered) {
      const isOrdered = ordered !== null;
      const indent = (bullet ?? ordered)![1]!.length;
      const items: string[][] = [];
      while (i < lines.length) {
        const current = lines[i]!;
        const item = isOrdered ? ORDERED.exec(current) : BULLET.exec(current);
        if (item && item[1]!.length === indent) {
          items.push([item[3]!]);
          i++;
          continue;
        }
        if (isBlank(current)) {
          // Una línea en blanco sigue en la lista solo si lo siguiente está sangrado o es otro elemento del mismo nivel.
          const next = lines[i + 1];
          const sameList = next !== undefined && ((isOrdered ? ORDERED : BULLET).exec(next)?.[1]?.length === indent || /^\s{2,}\S/.test(next));
          if (!sameList) break;
          items[items.length - 1]!.push('');
          i++;
          continue;
        }
        const indented = current.length - current.trimStart().length > indent;
        if (indented || (!startsBlock(current, lines[i + 1]) && items.length > 0)) {
          items[items.length - 1]!.push(current.slice(Math.min(indent + 2, current.length - current.trimStart().length)));
          i++;
          continue;
        }
        break;
      }
      blocks.push({ t: 'list', ordered: isOrdered, start: isOrdered ? Number(ordered![2]) : 1, items: items.map((it) => parseMarkdown(it.join('\n'))) });
      continue;
    }

    const paragraph: string[] = [];
    while (i < lines.length && !isBlank(lines[i]!) && (paragraph.length === 0 || !startsBlock(lines[i]!, lines[i + 1]))) paragraph.push(lines[i++]!.trim());
    blocks.push({ t: 'p', c: parseInline(paragraph.join('\n')) });
  }
  return blocks;
}

const WORD = /[\p{L}\p{N}]/u;

/** Elementos en línea: `código`, **negrita**, *cursiva* / _cursiva_, [texto](destino) y `\` para escapar. */
export function parseInline(text: string): Inline[] {
  const out: Inline[] = [];
  let buffer = '';
  const flush = () => {
    if (buffer !== '') out.push({ t: 'text', v: buffer });
    buffer = '';
  };
  let i = 0;
  while (i < text.length) {
    const c = text[i]!;
    if (c === '\\' && i + 1 < text.length && /[\\`*_[\]()#+\-.!|<>]/.test(text[i + 1]!)) {
      buffer += text[i + 1]!;
      i += 2;
      continue;
    }
    if (c === '`') {
      let ticks = 1;
      while (text[i + ticks] === '`') ticks++;
      const fence = '`'.repeat(ticks);
      const end = text.indexOf(fence, i + ticks);
      if (end > 0) {
        flush();
        const code = text.slice(i + ticks, end);
        out.push({ t: 'code', v: code.length > 1 && code.startsWith(' ') && code.endsWith(' ') ? code.slice(1, -1) : code });
        i = end + ticks;
        continue;
      }
      buffer += fence;
      i += ticks;
      continue;
    }
    if ((c === '*' || c === '_') && text[i + 1] === c) {
      const end = text.indexOf(c + c, i + 2);
      if (end > i + 2) {
        flush();
        out.push({ t: 'strong', c: parseInline(text.slice(i + 2, end)) });
        i = end + 2;
        continue;
      }
    }
    if (c === '*' || (c === '_' && !WORD.test(text[i - 1] ?? ''))) {
      let end = i + 1;
      while (end < text.length) {
        end = text.indexOf(c, end);
        if (end < 0) break;
        if (text[end + 1] !== c && (c !== '_' || !WORD.test(text[end + 1] ?? ''))) break;
        end += 2;
      }
      if (end > i + 1 && text[i + 1] !== ' ') {
        flush();
        out.push({ t: 'em', c: parseInline(text.slice(i + 1, end)) });
        i = end + 1;
        continue;
      }
    }
    if (c === '[') {
      const close = matching(text, i, '[', ']');
      if (close > i && text[close + 1] === '(') {
        const end = matching(text, close + 1, '(', ')');
        if (end > close) {
          flush();
          const target = text.slice(close + 2, end).trim().split(/\s+/)[0] ?? '';
          out.push({ t: 'link', href: safeHref(target), c: parseInline(text.slice(i + 1, close)) });
          i = end + 1;
          continue;
        }
      }
    }
    buffer += c;
    i++;
  }
  flush();
  return out;
}

/** Índice del cierre que empareja la apertura en `from` (con anidamiento), o -1. */
function matching(text: string, from: number, open: string, close: string): number {
  let depth = 0;
  for (let i = from; i < text.length; i++) {
    if (text[i] === '\\') {
      i++;
      continue;
    }
    if (text[i] === open) depth++;
    else if (text[i] === close && --depth === 0) return i;
  }
  return -1;
}
