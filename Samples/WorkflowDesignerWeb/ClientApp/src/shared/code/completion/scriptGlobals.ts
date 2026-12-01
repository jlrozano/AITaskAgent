// Autocompletado del JavaScript de un ScriptStep (§18): solo lo que el worker define de verdad. Fuente: el `Bootstrap` y `WrapStep` de
// AITaskAgent.Extensions.Script.Worker/ScriptRunner.cs (globales `log`, `console`, `context`, `hash`, `base64`, `uuid`, `date`, `path`,
// `require`, `host`, `nextStep`; el cuerpo del step es `function (input, context) { … }`) y ScriptProtocol.MaxNextSteps (50). Los objetos
// del worker están congelados (`Object.freeze`): no se les pueden añadir ni cambiar miembros.
// Una librería (`scripts/<nombre>.js`) no tiene `input` y sí `module`/`exports`. Si una función suya se usa como validador
// (`js:<librería>.<función>` en `validators`/`resultValidators`, §18.7), la llama el worker con un único parámetro `args`
// (`args.result`, `args.vars` y, solo en `validators`, `args.step`): en esa llamada no hay `input`, `context` ni `nextStep`.
// Los miembros de `args` y los esqueletos de validador vienen del servidor (`GET /code/snippets`, los de `language: 'javascript'`). Un hook
// JavaScript (§18.8, `js:<librería>.<función>` en `hooks:`) recibe igualmente un único `args`, con los miembros del slot (`hookSlots[].jsMembers`).
// Tras el punto se completa también lo estándar de ECMAScript que el worker tiene (Math, JSON, Object, Array, Date, Number, String) y, por el tipo
// del valor, los miembros de un texto, un número o un array; `args.result` y `args.input` siguen el schema del step si el diseñador lo conoce
// (`args.result.lineas[0].`).
import type { SchemaNode } from './jsonSchema';
import { schemaAt } from './jsonSchema';
import type { CodeCompletion, CodeCompletionContext, CodeCompletionResult, CodeCompletionSource } from '../types';

/** Un miembro del modelo: lo que se ofrece tras escribir su ruta (`hash.` → sha256, sha1, md5). */
export interface ScriptMember {
  label: string;
  type: 'function' | 'variable' | 'namespace' | 'property' | 'method';
  detail?: string;
  info: string;
  /** Plantilla de inserción (huecos `${}`). */
  snippet?: string;
  members?: ScriptMember[];
  /** Tipo del valor (para proponer sus miembros estándar tras el punto): `string`, `number`, `array`… */
  valueType?: string;
  /** Un valor JSON descrito por un schema: tras el punto se proponen sus propiedades (y `[n].` entra en sus elementos). */
  schema?: { root: SchemaNode; path: (string | number)[] };
}

const fn = (label: string, detail: string, info: string, snippet?: string): ScriptMember => ({ label, type: 'method', detail, info, snippet });

/** Globales del cuerpo de un ScriptStep. `host` y `require` se completan con lo que el paquete y el host ofrecen (ver `scriptGlobals`). */
export const SCRIPT_GLOBALS: readonly ScriptMember[] = [
  {
    label: 'input',
    type: 'variable',
    detail: 'entrada del step (JSON)',
    info:
      'Valor de entrada del step: el resultado del step anterior, ya convertido de JSON. Es una copia: cambiarlo no cambia nada fuera del script. ' +
      'Lo que devuelva `return` es el resultado del step.',
  },
  {
    label: 'context',
    type: 'namespace',
    detail: 'variables del pipeline',
    info: 'Variables del pipeline (metadatos del contexto), solo valores JSON. `get` devuelve una copia; `set` escribe la variable para los steps siguientes.',
    members: [
      fn('get', '(key) → valor | undefined', 'Lee la variable `key` del pipeline (copia JSON). undefined si no existe.', "get('${key}')"),
      fn('set', '(key, value)', 'Escribe la variable `key` del pipeline con `value` (se guarda como JSON; undefined se guarda como null).', "set('${key}', ${value})"),
    ],
  },
  { label: 'log', type: 'function', detail: '(...valores)', info: 'Escribe en el log del step con nivel información (los objetos salen como JSON).', snippet: 'log(${})' },
  {
    label: 'progress',
    type: 'function',
    detail: '(mensaje, actual?, total?)',
    info: 'Informa del progreso del paso: aparece en el visor de eventos de la ejecución (con «actual/total» si los das).',
    snippet: "progress('${mensaje}', ${actual}, ${total})",
  },
  {
    label: 'console',
    type: 'namespace',
    detail: 'log del step',
    info: 'Escribe en el log del step (ILogger), con el nivel del método.',
    members: ['log', 'info', 'warn', 'error', 'debug'].map((level) => fn(level, '(...valores)', `Log del step con nivel ${level === 'log' ? 'info' : level}.`, `${level}(\${})`)),
  },
  {
    label: 'hash',
    type: 'namespace',
    detail: 'resúmenes (hex)',
    info: 'Resúmenes criptográficos de un texto UTF-8, en hexadecimal.',
    members: ['sha256', 'sha1', 'md5'].map((name) => fn(name, '(texto) → hex', `Resumen ${name.toUpperCase()} del texto, en hexadecimal.`, `${name}(\${texto})`)),
  },
  {
    label: 'base64',
    type: 'namespace',
    detail: 'codificación Base64',
    info: 'Base64 sobre texto UTF-8.',
    members: [fn('encode', '(texto) → base64', 'Codifica el texto (UTF-8) en Base64.', 'encode(${texto})'), fn('decode', '(base64) → texto', 'Decodifica Base64 a texto UTF-8.', 'decode(${base64})')],
  },
  { label: 'uuid', type: 'namespace', detail: 'identificadores', info: 'Identificadores únicos.', members: [fn('v4', '() → texto', 'Un UUID v4 aleatorio.', 'v4()')] },
  {
    label: 'date',
    type: 'namespace',
    detail: 'fechas (cultura invariante)',
    info: 'Formatea y lee fechas con cultura invariante; zonas IANA o de Windows.',
    members: [
      fn('format', '(isoOMs, formato, zona?) → texto', 'Formatea una fecha ISO o milisegundos con un formato .NET (`yyyy-MM-dd`), opcionalmente en una zona horaria.', "format(${fecha}, '${yyyy-MM-dd}')"),
      fn('parse', '(texto, formato, zona?) → ISO', 'Lee una fecha con un formato .NET y la devuelve en ISO 8601.', "parse(${texto}, '${yyyy-MM-dd}')"),
    ],
  },
  {
    label: 'path',
    type: 'namespace',
    detail: 'rutas (texto, «/»)',
    info: 'Operaciones de texto sobre rutas con «/» (no tocan el disco).',
    members: [
      fn('join', '(...partes) → ruta', 'Une las partes con «/» y normaliza.', 'join(${})'),
      fn('normalize', '(ruta) → ruta', 'Quita «.», resuelve «..» y barras repetidas.', 'normalize(${ruta})'),
      fn('basename', '(ruta) → nombre', 'Último segmento de la ruta.', 'basename(${ruta})'),
      fn('dirname', '(ruta) → carpeta', 'La ruta sin su último segmento.', 'dirname(${ruta})'),
      fn('extname', '(ruta) → «.ext»', 'Extensión del último segmento, con el punto («» si no tiene).', 'extname(${ruta})'),
    ],
  },
  {
    label: 'require',
    type: 'function',
    detail: '(nombre) → exports',
    info: 'Abre una librería JS del paquete. Solo las declaradas en `uses` del step; cualquier otro nombre lanza un error.',
    snippet: "require('${nombre}')",
  },
  {
    label: 'host',
    type: 'namespace',
    detail: 'funciones del host',
    info: 'Funciones del host: `host.<ns>.<fn>(args)` solo existe para las de `allow` del step, y el host debe concederlas (si no, la llamada falla).',
  },
  {
    label: 'nextStep',
    type: 'function',
    detail: '({ type, id, ... })',
    info: 'Encola un step que se ejecutará después de este (misma forma que en el YAML v2). Como máximo 50; se descartan si el script falla.',
    snippet: "nextStep({ type: '${ScriptStep}', id: '${id}' })",
  },
];

export interface ScriptCompletionOptions {
  /** Librerías del paquete (`scripts/<nombre>.js`) para `require('…')`. */
  libraries?: readonly string[];
  /** Funciones del host conocidas (`ns.fn`), con su descripción. */
  hostFunctions?: readonly { name: string; description?: string | null; grantable?: boolean; object?: string | null }[];
  /** Texto de una librería (`scripts/<nombre>.js`): no hay `input`; sí `module` y `exports` (envoltorio CommonJS del worker). */
  library?: boolean;
  /** Solo con `library`: miembros del parámetro `args` de un validador JS (`args.result`, `args.step.name`…), para completar `args.`. */
  validatorMembers?: readonly ValidatorMember[];
  /** Solo con `library`: los de un hook JS (`hookSlots[].jsMembers`); si están, mandan sobre `validatorMembers`. */
  hookMembers?: readonly ValidatorMember[];
  /** Schemas que describen `args.result` y `args.input` (el `outputSchema`/`inputSchema` del step), para completar sus campos. */
  argsSchemas?: { result?: SchemaNode | null; input?: SchemaNode | null };
  /** Solo con `library`: esqueletos de validador JS (`exports.Nombre = function (args) {…}` con su cabecera). */
  validatorSnippets?: readonly ValidatorSnippet[];
}

/** Un miembro de `args` tal como lo describe el servidor (`JsMemberDto`). */
export interface ValidatorMember {
  path: string;
  type: string;
  access: string;
  meaning: string;
  /** Si un validador de resultado también lo recibe. */
  resultValidator: boolean;
}

/** Un snippet de validador JS (`CodeSnippetDto` de JavaScript). */
export interface ValidatorSnippet {
  kind: string;
  header: string;
  code: string;
  description?: string;
}

const ARGS_INFO =
  'Parámetro único de una función de la librería usada como validador (`js:<librería>.<función>` en validators o resultValidators). ' +
  'Devuelve true, false, un texto de error (vacío = válido) o `{ isValid, error }`.';

const HOOK_ARGS_INFO =
  'Parámetro único de una función de la librería usada como hook (`js:<librería>.<función>` en hooks). No devuelve nada: lo que cambie en ' +
  'sus miembros de escritura (y en `args.vars`) es su resultado; si no los toca, queda el valor por defecto.';

/** El tipo de valor de un miembro según su texto de tipo (`string | null` → `string`, `{ name: string }` → `object`, `JSON` → `json`). */
function valueTypeOf(type: string): string | undefined {
  const main = type.split('|')[0]!.trim();
  if (main.startsWith('{')) return 'object';
  return ['string', 'number', 'boolean', 'objeto'].includes(main) ? (main === 'objeto' ? 'object' : main) : main === 'JSON' ? 'json' : undefined;
}

/** El árbol `args` a partir de las rutas de los miembros (`args.step.name` cuelga de `args.step`). */
export function argsMember(members: readonly ValidatorMember[], hook = false, schemas: ScriptCompletionOptions['argsSchemas'] = {}): ScriptMember | null {
  const root: ScriptMember = { label: 'args', type: 'variable', detail: hook ? 'hook JS' : 'validador JS', info: hook ? HOOK_ARGS_INFO : ARGS_INFO, members: [] };
  for (const m of members) {
    const parts = m.path.split('.').filter((p) => p !== '');
    if (parts[0] !== 'args' || parts.length < 2) continue;
    let node = root;
    for (const part of parts.slice(1)) {
      node.members ??= [];
      let child = node.members.find((c) => c.label === part);
      if (!child) {
        child = { label: part, type: 'property', info: '' };
        node.members.push(child);
      }
      node = child;
    }
    const only = m.resultValidator ? '' : ' Solo lo reciben los validadores del step (validators:), no los de resultado.';
    node.detail = m.type;
    node.info = `${m.type}, ${m.access}: ${m.meaning}${only}`;
    node.valueType = valueTypeOf(m.type);
    const schema = parts.length === 2 && (parts[1] === 'result' || parts[1] === 'input') ? schemas?.[parts[1]] : null;
    if (schema) node.schema = { root: schema, path: [] };
  }
  return root.members!.length > 0 ? root : null;
}

// ── ECMAScript: lo estándar que tiene el worker, y los miembros por tipo de valor ─────────────────────────────────────────

const prop = (label: string, detail: string, info: string, valueType?: string): ScriptMember => ({ label, type: 'property', detail, info, valueType });

/** Miembros de un texto. */
export const STRING_MEMBERS: readonly ScriptMember[] = [
  prop('length', 'number', 'Número de caracteres.', 'number'),
  fn('includes', '(texto) → boolean', 'true si contiene el texto.', 'includes(${texto})'),
  fn('startsWith', '(texto) → boolean', 'true si empieza por el texto.', 'startsWith(${texto})'),
  fn('endsWith', '(texto) → boolean', 'true si termina por el texto.', 'endsWith(${texto})'),
  fn('indexOf', '(texto) → number', 'Posición de la primera aparición, o -1.', 'indexOf(${texto})'),
  fn('slice', '(desde, hasta?) → texto', 'Trozo del texto.', 'slice(${desde})'),
  fn('substring', '(desde, hasta?) → texto', 'Trozo del texto.', 'substring(${desde})'),
  fn('split', '(separador) → array', 'Parte el texto.', "split('${,}')"),
  fn('replace', '(buscar, poner) → texto', 'Sustituye la primera aparición (o todas con una expresión /g).', 'replace(${buscar}, ${poner})'),
  fn('trim', '() → texto', 'Sin espacios al principio ni al final.', 'trim()'),
  fn('toUpperCase', '() → texto', 'En mayúsculas.', 'toUpperCase()'),
  fn('toLowerCase', '() → texto', 'En minúsculas.', 'toLowerCase()'),
  fn('padStart', '(largo, relleno?) → texto', 'Rellena por la izquierda hasta el largo.', 'padStart(${largo})'),
  fn('match', '(expresión) → array | null', 'Coincidencias con una expresión regular.', 'match(${/x/})'),
];

/** Miembros de un número. */
export const NUMBER_MEMBERS: readonly ScriptMember[] = [
  fn('toFixed', '(decimales) → texto', 'El número con esos decimales.', 'toFixed(${2})'),
  fn('toString', '() → texto', 'El número como texto.', 'toString()'),
];

/** Miembros de un array. */
export const ARRAY_MEMBERS: readonly ScriptMember[] = [
  prop('length', 'number', 'Número de elementos.', 'number'),
  fn('map', '(f) → array', 'Un array nuevo con f(elemento) de cada uno.', 'map(function (x) { return ${x}; })'),
  fn('filter', '(f) → array', 'Los elementos para los que f devuelve true.', 'filter(function (x) { return ${x}; })'),
  fn('reduce', '(f, inicial) → valor', 'Acumula los elementos.', 'reduce(function (acc, x) { return ${acc}; }, ${0})'),
  fn('find', '(f) → elemento | undefined', 'El primero para el que f devuelve true.', 'find(function (x) { return ${x}; })'),
  fn('findIndex', '(f) → number', 'Posición del primero para el que f devuelve true, o -1.', 'findIndex(function (x) { return ${x}; })'),
  fn('some', '(f) → boolean', 'true si alguno cumple f.', 'some(function (x) { return ${x}; })'),
  fn('every', '(f) → boolean', 'true si todos cumplen f.', 'every(function (x) { return ${x}; })'),
  fn('forEach', '(f)', 'Llama a f con cada elemento.', 'forEach(function (x) { ${} })'),
  fn('includes', '(valor) → boolean', 'true si contiene el valor.', 'includes(${valor})'),
  fn('indexOf', '(valor) → number', 'Posición del valor, o -1.', 'indexOf(${valor})'),
  fn('join', '(separador) → texto', 'Los elementos unidos en un texto.', "join('${, }')"),
  fn('slice', '(desde, hasta?) → array', 'Copia de un trozo.', 'slice(${desde})'),
  fn('concat', '(...arrays) → array', 'Un array nuevo con los elementos de todos.', 'concat(${})'),
  fn('push', '(...valores) → number', 'Añade al final (en un miembro de escritura, el cambio se aplica al terminar).', 'push(${valor})'),
  fn('pop', '() → elemento', 'Quita y devuelve el último.', 'pop()'),
  fn('sort', '(f?) → array', 'Ordena en el sitio.', 'sort()'),
];

/** Globales de ECMAScript que el worker tiene (no son del Bootstrap: existen en cualquier V8). */
export const ECMASCRIPT_GLOBALS: readonly ScriptMember[] = [
  {
    label: 'JSON',
    type: 'namespace',
    detail: 'JSON',
    info: 'Convertir entre JSON y valores.',
    members: [fn('parse', '(texto) → valor', 'Lee un JSON.', 'parse(${texto})'), fn('stringify', '(valor, null?, sangría?) → texto', 'Escribe un JSON.', 'stringify(${valor})')],
  },
  {
    label: 'Math',
    type: 'namespace',
    detail: 'matemáticas',
    info: 'Funciones matemáticas.',
    members: [
      fn('round', '(x) → number', 'Redondea al entero más cercano.', 'round(${x})'),
      fn('floor', '(x) → number', 'Redondea hacia abajo.', 'floor(${x})'),
      fn('ceil', '(x) → number', 'Redondea hacia arriba.', 'ceil(${x})'),
      fn('abs', '(x) → number', 'Valor absoluto.', 'abs(${x})'),
      fn('min', '(...x) → number', 'El menor.', 'min(${})'),
      fn('max', '(...x) → number', 'El mayor.', 'max(${})'),
      fn('random', '() → number', 'Aleatorio entre 0 y 1.', 'random()'),
    ],
  },
  {
    label: 'Object',
    type: 'namespace',
    detail: 'objetos',
    info: 'Utilidades de objetos.',
    members: [
      fn('keys', '(obj) → array', 'Nombres de sus propiedades.', 'keys(${obj})'),
      fn('values', '(obj) → array', 'Valores de sus propiedades.', 'values(${obj})'),
      fn('entries', '(obj) → array', 'Pares [nombre, valor].', 'entries(${obj})'),
      fn('assign', '(destino, ...origen) → objeto', 'Copia propiedades.', 'assign(${destino}, ${origen})'),
    ],
  },
  { label: 'Array', type: 'namespace', detail: 'arrays', info: 'Utilidades de arrays.', members: [fn('isArray', '(x) → boolean', 'true si es un array.', 'isArray(${x})'), fn('from', '(x) → array', 'Array a partir de algo iterable.', 'from(${x})')] },
  {
    label: 'Number',
    type: 'namespace',
    detail: 'números',
    info: 'Utilidades de números.',
    members: [
      fn('isInteger', '(x) → boolean', 'true si es un entero.', 'isInteger(${x})'),
      fn('isFinite', '(x) → boolean', 'true si es un número finito.', 'isFinite(${x})'),
      fn('parseFloat', '(texto) → number', 'Lee un número decimal.', 'parseFloat(${texto})'),
      fn('parseInt', '(texto, base?) → number', 'Lee un entero.', 'parseInt(${texto}, 10)'),
    ],
  },
  { label: 'String', type: 'function', detail: '(x) → texto', info: 'Convierte a texto.', snippet: 'String(${x})' },
  { label: 'Date', type: 'namespace', detail: 'fechas', info: 'Fechas (para formatear con cultura invariante, mejor `date.format`).', members: [fn('now', '() → number', 'Milisegundos desde 1970.', 'now()'), fn('parse', '(texto) → number', 'Lee una fecha ISO.', 'parse(${texto})')] },
];

/** Los miembros estándar de un valor por su tipo, o ninguno. */
function membersOfType(valueType: string | undefined): readonly ScriptMember[] | undefined {
  return valueType === 'string' ? STRING_MEMBERS : valueType === 'number' ? NUMBER_MEMBERS : valueType === 'array' ? ARRAY_MEMBERS : undefined;
}

/** Las propiedades de un valor descrito por un schema (con sus tipos y descripciones), más los miembros estándar de su tipo. */
function schemaMembers(root: SchemaNode, path: readonly (string | number)[]): ScriptMember[] | undefined {
  const nodes = schemaAt(root, path);
  if (nodes.length === 0) return undefined;
  const out: ScriptMember[] = [];
  const seen = new Set<string>();
  let valueType: string | undefined;
  for (const node of nodes) {
    const types = Array.isArray(node.type) ? (node.type as string[]) : typeof node.type === 'string' ? [node.type] : [];
    if (types.includes('array')) valueType = 'array';
    else if (types.includes('string')) valueType ??= 'string';
    else if (types.includes('number') || types.includes('integer')) valueType ??= 'number';
    const properties = node.properties;
    if (properties && typeof properties === 'object' && !Array.isArray(properties)) {
      for (const [name, value] of Object.entries(properties as Record<string, unknown>)) {
        if (seen.has(name)) continue;
        seen.add(name);
        const child = (value && typeof value === 'object' ? value : {}) as SchemaNode;
        const childTypes = Array.isArray(child.type) ? (child.type as string[]).join(' | ') : typeof child.type === 'string' ? child.type : 'JSON';
        out.push({
          label: name,
          type: 'property',
          detail: childTypes,
          info: typeof child.description === 'string' ? `${childTypes}: ${child.description}` : `${childTypes} (del schema del step).`,
          schema: { root, path: [...path, name] },
        });
      }
    }
  }
  return [...out, ...(membersOfType(valueType) ?? [])];
}

/** Los miembros que siguen a un miembro: los suyos, los de su schema o los estándar de su tipo. */
function childrenOf(member: ScriptMember): readonly ScriptMember[] | undefined {
  if (member.members && member.members.length > 0) return member.members;
  if (member.schema) return schemaMembers(member.schema.root, member.schema.path);
  return membersOfType(member.valueType);
}

/** Lo que sigue a un elemento `[n]` de un miembro: los elementos de su schema (o nada si no se sabe). */
function itemOf(member: ScriptMember): ScriptMember | undefined {
  if (!member.schema) return undefined;
  return { label: '[]', type: 'property', info: '', schema: { root: member.schema.root, path: [...member.schema.path, 0] } };
}

/** Los esqueletos de validador JS como completados (`validator js`, `resultValidator js`); `Nombre` queda como hueco. */
export function validatorSnippetCompletions(snippets: readonly ValidatorSnippet[]): CodeCompletion[] {
  return snippets.map((s) => ({
    label: s.kind === 'resultValidator' ? 'resultValidator js' : 'validator js',
    type: 'function',
    detail: s.description,
    info: s.header,
    snippet: s.code.replace(/\bNombre\b/, '${Nombre}'),
    boost: -1,
  }));
}

const LIBRARY_GLOBALS: readonly ScriptMember[] = [
  { label: 'module', type: 'variable', detail: '{ exports }', info: 'El módulo de la librería: lo que se asigne a `module.exports` es lo que devuelve `require`.' },
  { label: 'exports', type: 'variable', detail: 'objeto', info: 'Atajo de `module.exports` al empezar la librería (añadirle propiedades las exporta).' },
];

/** El modelo de globales con `host.<ns>.<fn>` construido a partir de las funciones del host conocidas. */
export function scriptGlobals(options: ScriptCompletionOptions = {}): ScriptMember[] {
  const namespaces = new Map<string, ScriptMember[]>();
  for (const f of options.hostFunctions ?? []) {
    const dot = f.name.indexOf('.');
    if (dot <= 0) continue;
    const ns = f.name.slice(0, dot);
    const list = namespaces.get(ns) ?? [];
    const note = f.grantable === false ? ' Este host no la concede: la llamada fallará.' : '';
    const where = f.object
      ? `Método del objeto «${f.object}» de un plugin: en un ScriptStep tiene que estar en \`allow\`; un validador JS puede llamarlo.`
      : `Solo existe si está en \`allow\` del step.${note}`;
    list.push(fn(f.name.slice(dot + 1), '(args) → JSON', `${f.description ?? f.name}. ${where}`, `${f.name.slice(dot + 1)}(\${args})`));
    namespaces.set(ns, list);
  }
  const objects = new Set((options.hostFunctions ?? []).filter((f) => f.object).map((f) => f.name.slice(0, f.name.indexOf('.'))));
  const globals = [...SCRIPT_GLOBALS, ...ECMASCRIPT_GLOBALS].filter((g) => !(options.library && g.label === 'input')).map((g) =>
    g.label === 'host'
      ? {
          ...g,
          members: [...namespaces].map(([ns, members]) => ({
            label: ns,
            type: 'namespace' as const,
            info: objects.has(ns) ? `Objeto de script «${ns}» de un plugin.` : `Funciones del host «${ns}».`,
            members,
          })),
        }
      : g,
  );
  if (!options.library) return globals;
  const hook = (options.hookMembers?.length ?? 0) > 0;
  const args = argsMember((hook ? options.hookMembers : options.validatorMembers) ?? [], hook, options.argsSchemas ?? {});
  return [...LIBRARY_GLOBALS, ...(args ? [args] : []), ...globals];
}

const toCompletion = (m: ScriptMember, boost: number): CodeCompletion => ({ label: m.label, type: m.type, detail: m.detail, info: m.info, snippet: m.snippet, boost });

/**
 * `a.b.c` justo antes del cursor: la ruta (`['a','b']`) y la palabra a medio escribir (`c`), o null si no es una ruta de identificadores. Un
 * índice `a.lista[0].` es el segmento `[]` (un elemento del array): `['a', 'lista', '[]']`.
 */
export function pathBefore(text: string, pos: number): { path: string[]; word: string; from: number } | null {
  const match = /((?:[A-Za-z_$][\w$]*(?:\s*\[[^\[\].]*\])*\s*\.\s*)*)([A-Za-z_$][\w$]*)?$/.exec(text.slice(Math.max(0, pos - 200), pos));
  if (!match || match[0] === '') return null;
  const word = match[2] ?? '';
  const path: string[] = [];
  for (const segment of (match[1] ?? '').split('.').map((p) => p.trim()).filter((p) => p !== '')) {
    const name = /^[A-Za-z_$][\w$]*/.exec(segment)![0];
    path.push(name);
    for (let n = (segment.match(/\[/g) ?? []).length; n > 0; n--) path.push('[]');
  }
  // Tras un punto precedido de algo que no es un identificador (`foo().`, `(x).`) no hay ruta que resolver.
  const before = text.slice(0, pos - match[0].length).trimEnd();
  if (path.length > 0 && /[)\]]$/.test(before)) return null;
  if (path.length === 0 && /\.\s*$/.test(before)) return null;
  return { path, word, from: pos - word.length };
}

/** Dentro de una cadena o un comentario no se completa (aproximado: comillas y `//` de la línea actual). */
function inStringOrComment(text: string, pos: number): boolean {
  const line = text.slice(text.lastIndexOf('\n', pos - 1) + 1, pos);
  let quote: string | null = null;
  for (let i = 0; i < line.length; i++) {
    const c = line[i]!;
    if (quote) {
      if (c === '\\') i++;
      else if (c === quote) quote = null;
    } else if (c === '"' || c === "'" || c === '`') quote = c;
    else if (c === '/' && line[i + 1] === '/') return true;
  }
  return quote !== null;
}

/** `require('` + nombre a medio escribir: propone las librerías del paquete. */
function requireCompletion(context: CodeCompletionContext, libraries: readonly string[]): CodeCompletionResult | null {
  const match = /\brequire\(\s*(['"])([\w.-]*)$/.exec(context.text.slice(Math.max(0, context.pos - 120), context.pos));
  if (!match) return null;
  return {
    from: context.pos - match[2]!.length,
    options: libraries.map((name) => ({ label: name, type: 'namespace', detail: 'librería del paquete', info: `scripts/${name}.js. Debe estar en \`uses\` del step.` })),
    validFor: /^[\w.-]*$/,
  };
}

/**
 * Fuente de autocompletado de los globales del ScriptStep (y de `require('…')`). Las palabras clave y los snippets genéricos los pone el
 * lenguaje; en una librería se suman `args` y los esqueletos de validador JS.
 */
export function scriptCompletionSource(options: ScriptCompletionOptions = {}): CodeCompletionSource {
  const model = scriptGlobals(options);
  const snippets = options.library ? validatorSnippetCompletions(options.validatorSnippets ?? []) : [];
  return (context) => {
    const required = requireCompletion(context, options.libraries ?? []);
    if (required) return required;
    if (inStringOrComment(context.text, context.pos)) return null;
    const target = pathBefore(context.text, context.pos);
    if (!target) return null;
    if (target.path.length === 0) {
      if (target.word === '' && !context.explicit) return null;
      return { from: target.from, options: [...model.map((m) => toCompletion(m, 1)), ...snippets], validFor: /^[\w$]*$/ };
    }
    let current: ScriptMember | undefined;
    let members: readonly ScriptMember[] | undefined = model;
    for (const segment of target.path) {
      current = segment === '[]' ? (current ? itemOf(current) : undefined) : members?.find((m) => m.label === segment);
      members = current ? childrenOf(current) : undefined;
      if (!current) break;
    }
    if (!members || members.length === 0) return null;
    return { from: target.from, options: members.map((m) => toCompletion(m, 2)), validFor: /^[\w$]*$/ };
  };
}
