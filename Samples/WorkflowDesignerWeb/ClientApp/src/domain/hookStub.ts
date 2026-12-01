// Stub de un hook o validador, parte pura (§14-§15, §18.7, §18.8). En C#: método con la firma de un slot de `hooks:` (desde 2026-10-23, la
// forma sin `next`: `Task Nombre(TArgs args)`, que cambia el miembro de escritura de `args`), nombre sugerido y único, inserción en
// `csharp/shared.cs` y búsqueda del método enlazado; los hooks se registran como `Clase.Método` (§15.6) y aquí se usa la clase `Hooks`. En
// JavaScript: función exportada por una librería del paquete (`scripts/<librería>.js`), que se enlaza como `js:<librería>.<función>`.
import type { HookParameterDto, HookSlotDto } from '../api/types';

export const STUB_CLASS = 'Hooks';

/** Forma del delegado de un slot: lo que hace falta para escribir un método que se pueda enlazar a él. */
export interface StubShape {
  returnType: string;
  parameters: HookParameterDto[];
}

/** Parte `a, b<c, d>, (e, f)` por las comas de primer nivel (fuera de `<>` y `()`). */
function splitTop(text: string): string[] {
  const parts: string[] = [];
  let depth = 0;
  let from = 0;
  for (let i = 0; i < text.length; i++) {
    const c = text[i]!;
    if (c === '<' || c === '(') depth++;
    else if (c === '>' || c === ')') depth--;
    else if (c === ',' && depth === 0) {
      parts.push(text.slice(from, i).trim());
      from = i + 1;
    }
  }
  parts.push(text.slice(from).trim());
  return parts.filter((p) => p !== '');
}

/** Deduce la forma del texto de la firma (`Func<..>`, `Action<..>`, `HookAround<..>`), o null si no la reconoce. */
export function shapeFromSignature(signature: string): StubShape | null {
  const match = /^(Func|Action|HookAround)<(.*)>$/s.exec(signature.trim());
  if (!match) return null;
  const args = splitTop(match[2]!);
  const named = (types: string[]): HookParameterDto[] => types.map((type) => ({ type, name: 'args' }));
  switch (match[1]) {
    case 'Action':
      return { returnType: 'void', parameters: named(args) };
    case 'HookAround':
      return args.length === 2 ? { returnType: `Task<${args[1]}>`, parameters: [{ type: args[0]!, name: 'args' }, { type: `Func<Task<${args[1]}>>`, name: 'next' }] } : null;
    default:
      return args.length >= 1 ? { returnType: args[args.length - 1]!, parameters: named(args.slice(0, -1)) } : null;
  }
}

/** Forma del slot: la estructurada que da el servidor o, si no la trae (servidor antiguo), la deducida del texto. null = no se puede escribir. */
export function stubShape(slot: Pick<HookSlotDto, 'signature' | 'returnType' | 'parameters'>): StubShape | null {
  if (slot.returnType !== undefined && slot.parameters) return { returnType: slot.returnType, parameters: slot.parameters };
  return shapeFromSignature(slot.signature);
}

const PASCAL = (text: string) => (text === '' ? text : text[0]!.toUpperCase() + text.slice(1));

/** `texto` como identificador de C#: lo que no es letra, cifra o `_` pasa a `_`, y no empieza por cifra. */
export function identifier(text: string): string {
  const clean = text.replace(/[^A-Za-z0-9_]/g, '_');
  return /^[0-9]/.test(clean) ? `_${clean}` : clean || '_';
}

/** Hay un identificador con ese nombre seguido de «(» (declaración o llamada) en el texto. */
function usesMethod(text: string, name: string): boolean {
  return new RegExp(`\\b${name}\\s*\\(`).test(text);
}

/** `<IdDelStep>_<Slot>`, con un sufijo numérico si el texto de la unidad ya tiene un método con ese nombre. */
export function suggestMethodName(stepId: string, slotName: string, unitText: string): string {
  const base = `${identifier(stepId)}_${PASCAL(identifier(slotName))}`;
  let name = base;
  for (let n = 2; usesMethod(unitText, name); n++) name = `${base}${n}`;
  return name;
}

/** ¿Es un nombre de método válido (identificador de C#)? */
export function isIdentifier(name: string): boolean {
  return /^[A-Za-z_][A-Za-z0-9_]*$/.test(name);
}

const toLiteral = (text: string) => `"${text.replace(/\\/g, '\\\\').replace(/"/g, '\\"').replace(/\r?\n/g, ' ')}"`;

/** Cuerpo que compila para un método con ese retorno y parámetros: `Task` termina sin más; la forma antigua con `next` delega en él; el resto lanza. */
export function stubBody(shape: StubShape): string {
  if (shape.returnType === 'Task') return 'return Task.CompletedTask;';
  if (shape.returnType === 'void') return '';
  const around = shape.parameters.length === 2 && shape.parameters[1]!.name === 'next' && shape.returnType.startsWith('Task<');
  return around ? 'return next();' : 'throw new NotImplementedException();';
}

/**
 * Método `[Hook]` con la firma del slot y un cuerpo que compila (`stubBody`): en un slot «alrededor», la forma sin `next`, que no devuelve
 * nada y deja el valor por defecto si no toca `args`. Sin sangrar: lo sangra `insertStub`.
 */
export function buildStub(slot: HookSlotDto, methodName: string, shape: StubShape): string {
  const description = `Slot «${slot.name}»${slot.description ? `: ${slot.description}` : ''}`;
  const parameters = shape.parameters.map((p) => `${p.type} ${p.name}`).join(', ');
  const body = stubBody(shape);
  // La cabecera (qué es cada parámetro y los miembros de sus clases) la escribe el servidor: una sola fuente por slot.
  const header = slot.header ? slot.header.replace(/\r\n/g, '\n').split('\n') : [];
  return [...header, `[Hook(Description = ${toLiteral(description)})]`, `public static ${shape.returnType} ${methodName}(${parameters})`, '{', ...(body ? [`    ${body}`] : []), '}'].join('\n');
}

/** El método de un validador a partir del snippet del servidor (`GET /code/snippets`: cabecera, atributo y método `Nombre`), con su nombre. */
export function validatorStub(snippetCode: string, methodName: string): string {
  return snippetCode.replace(/\bNombre\b/, methodName);
}

/** ¿Un registrado con esa firma encaja en el slot? Vale cualquiera de las firmas que el motor enlaza (`signatures`) o, sin ellas, `signature`. */
export function slotAccepts(slot: Pick<HookSlotDto, 'signature' | 'signatures'>, signature: string, same: (a: string, b: string) => boolean): boolean {
  const accepted = slot.signatures && slot.signatures.length > 0 ? slot.signatures : [slot.signature];
  return accepted.some((s) => same(s, signature));
}

// ── JavaScript (§18.7, §18.8) ───────────────────────────────────────────────────────────────────────────────────────

export type HookLanguage = 'csharp' | 'javascript';

export const JS_PREFIX = 'js:';

/** El lenguaje de un nombre enlazado: `js:…` es JavaScript; cualquier otro, C#. */
export function languageOfName(name: string | undefined | null): HookLanguage {
  return name?.startsWith(JS_PREFIX) ? 'javascript' : 'csharp';
}

/** `js:<librería>.<función>` → sus partes (la librería es lo que va antes del último punto), o null. */
export function parseJsName(name: string): { library: string; fn: string } | null {
  if (!name.startsWith(JS_PREFIX)) return null;
  const rest = name.slice(JS_PREFIX.length).trim();
  const dot = rest.lastIndexOf('.');
  if (dot <= 0 || dot === rest.length - 1) return null;
  return { library: rest.slice(0, dot), fn: rest.slice(dot + 1) };
}

/** ¿Es un identificador de JavaScript válido para una función exportada? */
export function isJsIdentifier(name: string): boolean {
  return /^[A-Za-z_$][A-Za-z0-9_$]*$/.test(name);
}

/** ¿Es un nombre de librería válido (`scripts/<nombre>.js`)? */
export function isLibraryName(name: string): boolean {
  return /^[A-Za-z0-9._-]+$/.test(name);
}

const exportsPattern = (fn: string) => new RegExp(`\\b(?:module\\.)?exports\\.${fn.replace(/\$/g, '\\$')}\\s*=`);

/** `<idDelStep>_<slot>` como identificador de JS, con un sufijo si la librería ya exporta una función con ese nombre. */
export function suggestJsFunctionName(stepId: string, slotName: string, libraryText: string): string {
  const base = `${identifier(stepId)}_${identifier(slotName)}`;
  let name = base;
  for (let n = 2; exportsPattern(name).test(libraryText); n++) name = `${base}${n}`;
  return name;
}

/** ¿La librería ya exporta una función con ese nombre? */
export function exportsFunction(libraryText: string, fn: string): boolean {
  return exportsPattern(fn).test(libraryText);
}

/**
 * Función exportada con la cabecera de estructura del servidor (`jsHeader` del slot o `header` del snippet JS) y un cuerpo: vacío en un hook
 * (no devuelve nada; lo que cambie en `args` es su resultado), `return true;` en un validador.
 */
export function buildJsStub(header: string | undefined, fn: string, validator: boolean): string {
  const lines = header ? header.replace(/\r\n/g, '\n').split('\n') : [];
  return [...lines, `exports.${fn} = function (args) {`, ...(validator ? ['  return true;'] : []), '};'].join('\n');
}

/** Añade la función al final de la librería (separada por una línea en blanco); devuelve el texto nuevo y la línea (desde 1) de `exports.fn`. */
export function insertJsFunction(libraryText: string, stub: string, fn: string): { text: string; line: number } {
  const eol = libraryText.includes('\r\n') ? '\r\n' : '\n';
  const head = libraryText.replace(/\r\n/g, '\n').replace(/\s+$/, '');
  const next = head === '' ? `${stub}\n` : `${head}\n\n${stub}\n`;
  return { text: next.replace(/\n/g, eol), line: findJsFunctionLine(next, fn) ?? 1 };
}

/** Línea (desde 1) de `exports.<fn> =` en la librería, o null. */
export function findJsFunctionLine(libraryText: string, fn: string): number | null {
  const text = libraryText.replace(/\r\n/g, '\n');
  const found = exportsPattern(fn).exec(text);
  return found ? lineOf(text, found.index) : null;
}

/** Índice de la `}` que cierra la llave abierta en `open`, o -1 (salta cadenas, caracteres y comentarios). */
function closingBrace(text: string, open: number): number {
  let depth = 0;
  for (let i = open; i < text.length; i++) {
    const c = text[i]!;
    const next = text[i + 1];
    if (c === '/' && next === '/') {
      while (i < text.length && text[i] !== '\n') i++;
    } else if (c === '/' && next === '*') {
      const end = text.indexOf('*/', i + 2);
      if (end < 0) return -1;
      i = end + 1;
    } else if (c === '@' && next === '"') {
      i += 2;
      while (i < text.length && !(text[i] === '"' && text[i + 1] !== '"')) i += text[i] === '"' ? 2 : 1;
    } else if (c === '"' || c === "'") {
      i++;
      while (i < text.length && text[i] !== c) i += text[i] === '\\' ? 2 : 1;
    } else if (c === '{') depth++;
    else if (c === '}' && --depth === 0) return i;
  }
  return -1;
}

const QUALIFIED = /global::((?:[A-Za-z_]\w*\.)+)([A-Za-z_]\w*)/g;

/**
 * Los tipos `global::Ns.Tipo` del stub (el servidor cualifica los de espacios de nombres que la unidad no importa) pasan a `Tipo`, y se
 * devuelven los `Ns` que hay que importar. Un `using` solo resuelve nombres: no da acceso a un ensamblado que la unidad no referencia.
 */
export function importNamespaces(stub: string): { stub: string; namespaces: string[] } {
  const namespaces = new Set<string>();
  const short = stub.replace(QUALIFIED, (_, ns: string, name: string) => {
    namespaces.add(ns.slice(0, -1));
    return name;
  });
  return { stub: short, namespaces: [...namespaces].sort() };
}

const escapeRegExp = (text: string) => text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

/** Las líneas `using Ns;` que faltan en la unidad para esos espacios de nombres (un `using` ya escrito, con o sin `global`, cuenta). */
export function missingUsings(unitText: string, namespaces: string[]): string[] {
  return namespaces
    .filter((ns) => !new RegExp(`^\\s*(?:global\\s+)?using\\s+${escapeRegExp(ns)}\\s*;`, 'm').test(unitText))
    .map((ns) => `using ${ns};`);
}

/** El stub como se insertará: con nombres simples y, encima, los `using` que la unidad no tiene (vista previa del diálogo). */
export function previewStub(unitText: string, stub: string): string {
  const imported = importNamespaces(stub);
  const usings = missingUsings(unitText, imported.namespaces);
  return usings.length > 0 ? `${usings.join('\n')}\n…\n\n${imported.stub}` : imported.stub;
}

/** Añade las líneas `using` tras los `using` del principio de la unidad (o al principio, separadas por una línea en blanco). */
function addUsings(text: string, usings: string[]): string {
  if (usings.length === 0) return text;
  const lines = text.split('\n');
  let last = -1;
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i]!.trim();
    if (/^(?:global\s+)?using\s+[^=(]+;$/.test(line)) last = i;
    else if (line !== '' && !line.startsWith('//')) break;
  }
  if (last >= 0) {
    lines.splice(last + 1, 0, ...usings);
    return lines.join('\n');
  }
  return text.trim() === '' ? `${usings.join('\n')}\n` : `${usings.join('\n')}\n\n${text}`;
}

export interface InsertedStub {
  text: string;
  /** Nombre con el que se registra el hook (`Clase.Método`). */
  hookName: string;
  /** Línea (desde 1) de la firma del método en el texto nuevo. */
  line: number;
}

function indent(code: string, spaces: string): string {
  return code
    .split('\n')
    .map((l) => (l === '' ? l : spaces + l))
    .join('\n');
}

const lineOf = (text: string, index: number) => text.slice(0, index).split('\n').length;

/**
 * Inserta el método en la clase `public static class Hooks` de la unidad (la última llave de la clase) o, si no la hay o no se puede
 * delimitar, añade al final una clase nueva (`Hooks`, o `Hooks2`... si ese nombre ya lo usa otra cosa). Los tipos `global::Ns.Tipo` del
 * stub se escriben `Tipo` y la unidad gana los `using Ns;` que le falten, para que el cuerpo también pueda usar esos tipos por su nombre.
 */
export function insertStub(unitText: string, fullStub: string, methodName: string): InsertedStub {
  const eol = unitText.includes('\r\n') ? '\r\n' : '\n';
  const imported = importNamespaces(fullStub);
  const stub = imported.stub;
  const plain = unitText.replace(/\r\n/g, '\n');
  const text = addUsings(plain, missingUsings(plain, imported.namespaces));
  const decl = new RegExp(`\\bpublic\\s+static\\s+(?:partial\\s+)?class\\s+${STUB_CLASS}\\b[^{]*\\{`).exec(text);
  if (decl) {
    const open = decl.index + decl[0].length - 1;
    const close = closingBrace(text, open);
    if (close > open) {
      const before = text.slice(0, close).replace(/\s+$/, '');
      const body = `\n\n${indent(stub, '    ')}\n`;
      const next = `${before}${body}${text.slice(close)}`;
      const at = next.indexOf(`${methodName}(`, before.length);
      return { text: next.replace(/\n/g, eol), hookName: `${STUB_CLASS}.${methodName}`, line: lineOf(next, at) };
    }
  }
  let cls = STUB_CLASS;
  for (let n = 2; new RegExp(`\\bclass\\s+${cls}\\b`).test(text); n++) cls = `${STUB_CLASS}${n}`;
  const block = `public static class ${cls}\n{\n${indent(stub, '    ')}\n}\n`;
  const head = text.replace(/\s+$/, '');
  const next = head === '' ? block : `${head}\n\n${block}`;
  const at = next.lastIndexOf(`${methodName}(`);
  return { text: next.replace(/\n/g, eol), hookName: `${cls}.${methodName}`, line: lineOf(next, at) };
}

/** Línea (desde 1) del método de un hook registrado como `Clase.Método`, o null si el texto no lo declara. */
export function findHookLine(unitText: string, hookName: string): number | null {
  const dot = hookName.lastIndexOf('.');
  if (dot < 0) return null;
  const cls = hookName.slice(0, dot).split('.').pop()!;
  const method = hookName.slice(dot + 1);
  const text = unitText.replace(/\r\n/g, '\n');
  const classAt = new RegExp(`\\bclass\\s+${cls}\\b`).exec(text);
  const from = classAt?.index ?? 0;
  const found = new RegExp(`\\b${method}\\s*\\(`).exec(text.slice(from));
  if (!found) return null;
  // El método viene tras su atributo: la línea que se enseña es la del atributo si lo hay justo encima.
  const line = lineOf(text, from + found.index);
  const lines = text.split('\n');
  return /^\s*\[/.test(lines[line - 2] ?? '') ? line - 1 : line;
}

/** Posición (índice de carácter) del comienzo de la línea `line` (desde 1). */
export function lineStart(text: string, line: number): number {
  const lines = text.split('\n');
  return lines.slice(0, Math.max(0, Math.min(line, lines.length) - 1)).reduce((sum, l) => sum + l.length + 1, 0);
}

// ── Stub editable desde el principio (2026-10-24) ─────────────────────────────────────────────────────────────────────────

/** La base del nombre sugerido (`<IdDelStep>_<Slot>` en C#, `<idDelStep>_<slot>` en JS), sin el sufijo numérico de `suggest…`. */
export function stubBaseName(stepId: string, slotName: string, language: HookLanguage): string {
  return language === 'csharp' ? `${identifier(stepId)}_${PASCAL(identifier(slotName))}` : `${identifier(stepId)}_${identifier(slotName)}`;
}

/**
 * Cambia el nombre del método `oldName` declarado en el texto (`static … oldName(`) por `newName`; null si el texto ya no lo declara (el usuario
 * lo borró o lo renombró a mano). Solo la declaración: el stub no se llama a sí mismo.
 */
export function renameMethod(text: string, oldName: string, newName: string): string | null {
  // El tipo de retorno puede llevar paréntesis (una tupla: `Task<(bool IsValid, string? Error)>`).
  const found = new RegExp(String.raw`(\bstatic\b[^;{}=]*?\s)` + escapeRegExp(oldName) + String.raw`(\s*\()`).exec(text);
  if (!found) return null;
  return text.slice(0, found.index) + found[1] + newName + found[2] + text.slice(found.index + found[0].length);
}

/** Cambia `exports.oldName =` por `exports.newName =`; null si la librería ya no la exporta. */
export function renameJsFunction(text: string, oldName: string, newName: string): string | null {
  const found = exportsPattern(oldName).exec(text);
  if (!found) return null;
  return text.slice(0, found.index) + found[0].replace(new RegExp(escapeRegExp(oldName) + String.raw`(\s*=)$`), `${newName}$1`) + text.slice(found.index + found[0].length);
}

/**
 * Un stub de este slot que ya está en la unidad con otro nombre: un método `static` que se llama como la base sugerida (con o sin sufijo
 * numérico) y recibe `argsType`. Devuelve su nombre de método, o null. Así reabrir el diálogo de un slot libre no inserta un duplicado.
 */
export function findSlotStub(unitText: string, base: string, argsType: string | null): string | null {
  const type = argsType ? String.raw`(?:global::)?(?:[A-Za-z_]\w*\.)*` + escapeRegExp(argsType) + String.raw`\s+\w+` : '[^)]*';
  const found = new RegExp(String.raw`\bstatic\b[^;{}=]*?\s(` + escapeRegExp(base) + String.raw`\d*)\s*\(\s*` + type + String.raw`\s*\)`).exec(unitText);
  return found ? found[1]! : null;
}

/** El nombre corto del tipo del primer parámetro (`PostProcessArgs` de `global::AITaskAgent.Core.Hooks.PostProcessArgs`), o null. */
export function firstParameterType(parameters: readonly { type: string }[] | undefined, code?: string): string | null {
  const raw = parameters?.[0]?.type ?? (code ? /\bNombre\s*\(\s*([\w.:]+)\s+\w+/.exec(code)?.[1] : undefined);
  return raw ? raw.split('.').pop()!.replace(/^global::/, '') : null;
}

/** Una función de este slot que ya exporta alguna librería (`exports.<base><n> =`): `{ library, fn }`, o null. */
export function findJsSlotStub(libraries: readonly { name: string; text: string }[], base: string): { library: string; fn: string } | null {
  const pattern = new RegExp(String.raw`\b(?:module\.)?exports\.(` + escapeRegExp(base) + String.raw`\d*)\s*=`);
  for (const library of libraries) {
    const found = pattern.exec(library.text);
    if (found) return { library: library.name, fn: found[1]! };
  }
  return null;
}
