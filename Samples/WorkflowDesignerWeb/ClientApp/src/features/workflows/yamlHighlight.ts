// Resaltado ligero de YAML por líneas (claves, cadenas, números, constantes y comentarios). Sin librerías: es solo
// presentación, no un analizador; la concatenación de los tokens de una línea es siempre la línea original.
export type YamlTokenKind = 'key' | 'string' | 'number' | 'const' | 'comment' | 'punct' | 'text';

export interface YamlToken {
  kind: YamlTokenKind;
  text: string;
}

const KEY = /^("[^"]*"|'[^']*'|[^\s:#'"-][^:#]*?|-[^\s:#][^:#]*?)(:)(?=\s|$)/;

function classifyValue(value: string): YamlTokenKind {
  const v = value.trim();
  if (v === '') return 'text';
  if (/^(true|false|null|~)$/i.test(v)) return 'const';
  if (/^[-+]?(\d+\.?\d*|\.\d+)([eE][-+]?\d+)?$/.test(v)) return 'number';
  if (/^["'].*["']$/.test(v) || /^[|>][-+]?\d*$/.test(v)) return 'string';
  if (/^[[{]/.test(v)) return 'text';
  return 'string';
}

function valueTokens(rest: string): YamlToken[] {
  if (rest === '') return [];
  const quoted = /^\s*["']/.test(rest);
  const hash = quoted ? -1 : rest.search(/\s#/);
  const body = hash === -1 ? rest : rest.slice(0, hash);
  const tokens: YamlToken[] = [];
  const lead = /^\s*/.exec(body)![0];
  if (lead) tokens.push({ kind: 'text', text: lead });
  const core = body.slice(lead.length);
  if (core) tokens.push({ kind: classifyValue(core), text: core });
  if (hash !== -1) tokens.push({ kind: 'comment', text: rest.slice(hash) });
  return tokens;
}

export function tokenizeYamlLine(line: string): YamlToken[] {
  const lead = /^\s*(?:-\s+)*/.exec(line)![0];
  const tokens: YamlToken[] = [];
  if (lead) tokens.push({ kind: 'punct', text: lead });
  let rest = line.slice(lead.length);
  if (rest.startsWith('#')) return [...tokens, { kind: 'comment', text: rest }];
  const key = KEY.exec(rest);
  if (key) {
    tokens.push({ kind: 'key', text: key[1]! }, { kind: 'punct', text: ':' });
    rest = rest.slice(key[0].length);
  }
  tokens.push(...valueTokens(rest));
  return tokens;
}
