// Plantillas de steps simuladas (especificación §6.3 y §7): la biblioteca de plantillas con sus operaciones (listar, leer, guardar,
// renombrar, borrar, importar, exportar), «Guardar como plantilla» (candidatos y creación), insertar (`instantiate`, que escribe
// schemas y prompts en la copia de trabajo y anota el origen) y el estado de los orígenes. Todo por copia, sin vínculos.
import { isValidResourceName } from '../domain/ids';
import { ApiError } from './client';
import {
  candidatesOf,
  clone,
  contentHash,
  countSteps,
  escapeLiteral,
  mapTree,
  parameterChoiceErrors,
  referencedParams,
  remapIds,
  renameIds,
  requirementsOf,
  resolveParams,
  substituteSteps,
  substituteValue,
  walk,
} from './mockTemplateEngine';
import type { PackageContent } from './mockPackages';
import type {
  CreateTemplateRequest,
  InstantiateTemplateRequest,
  InstantiateTemplateResult,
  JsonSchema,
  JsonValue,
  LibraryItemDto,
  PackageExportDto,
  StepNodeDto,
  SuggestTemplateRequest,
  TemplateContentDto,
  TemplateDetailDto,
  TemplateOriginDto,
  TemplateSelectionDto,
  WorkflowDocumentDto,
  WorkflowLayoutDto,
  XYPosition,
} from './types';

function failure(status: number, code: string, message: string, errors: unknown[] = []): ApiError {
  return new ApiError(status, message, errors as never, { error: message, code });
}

interface TemplateRecord {
  id: string;
  description?: string;
  updatedAt: string;
  parameters?: JsonSchema;
  steps: StepNodeDto[];
  layout?: WorkflowLayoutDto;
  schemas: Record<string, JsonValue>;
  prompts: Record<string, string>;
}

const script = (id: string, body: string): StepNodeDto => ({ id, type: 'ScriptStep', properties: { script: body } });

function seeds(): Map<string, TemplateRecord> {
  const at = new Date(2026, 9, 3).toISOString();
  const withCuento: TemplateRecord = {
    id: 't0000000000000000000000000000001',
    description: 'Antepone el último cuento a la petición, llama a un LLM y guarda la respuesta en la memoria.',
    updatedAt: at,
    parameters: {
      type: 'object',
      properties: {
        encabezado: { type: 'string', default: 'Petición', description: 'Título de la petición bajo el cuento' },
        perfil: { type: 'string', description: 'Perfil LLM', 'x-editor': 'profile' },
        promptSistema: { type: 'string', description: 'Nombre del prompt de sistema', 'x-editor': 'prompt' },
        claveGuardado: { type: 'string', default: '', description: 'Clave de context.set; vacío = no guardar' },
        maxTokens: { type: 'integer', minimum: 1, description: 'Tope de tokens de la respuesta' },
      },
      required: ['perfil', 'promptSistema'],
      additionalProperties: false,
    },
    steps: [
      script('contexto', 'const story = context.get("lastStory");\nreturn story ? "## ${{ params.encabezado }}\\n" + story : input;'),
      {
        id: 'responder',
        type: 'LlmStep',
        outputSchema: 'Veredicto',
        properties: { profileName: '${{ params.perfil }}', useConversationHistory: false, systemPrompt: '${{ params.promptSistema }}', userPrompt: 'reviewer_prompt', maxTokens: '${{ params.maxTokens }}' },
      },
      script('guardar', 'const key = "${{ params.claveGuardado }}";\nif (key) context.set(key, input);\nreturn input;'),
    ],
    layout: { version: 1, positions: { contexto: { x: 0, y: 0 }, responder: { x: 0, y: 130 }, guardar: { x: 0, y: 260 } } },
    schemas: { Veredicto: { type: 'object', properties: { aprobado: { type: 'boolean' } }, required: ['aprobado'] } },
    prompts: { reviewer_prompt: 'Revisa el texto y decide si se aprueba.\n\n{{input}}\n\nTítulo: ${{ params.encabezado }}' },
  };
  const loop: TemplateRecord = {
    id: 't0000000000000000000000000000002',
    description: 'Repite un cuerpo hasta n vueltas o hasta que `done` sea verdadero.',
    updatedAt: at,
    parameters: { type: 'object', properties: { n: { type: 'integer', minimum: 1, default: 3, description: 'Vueltas como máximo' } }, additionalProperties: false },
    steps: [
      {
        id: 'repetir',
        type: 'LoopStep',
        properties: { maxIterations: '${{ params.n }}' },
        containers: { steps: [script('afinar', 'return input;'), { id: 'cortar', type: 'BreakStep', properties: { when: 'input.done' } }] },
      },
    ],
    layout: { version: 1, positions: { repetir: { x: 0, y: 0 }, afinar: { x: 20, y: 50 }, cortar: { x: 20, y: 150 } } },
    schemas: {},
    prompts: {},
  };
  const plain: TemplateRecord = {
    id: 't0000000000000000000000000000003',
    description: 'Un único script que devuelve su entrada.',
    updatedAt: at,
    steps: [script('pasar', 'return input;')],
    schemas: {},
    prompts: {},
  };
  return new Map([
    ['ConCuentoActual', withCuento],
    ['repetir-hasta', loop],
    ['solo-script', plain],
  ]);
}

const keyOf = (name: string) => name.toLowerCase();
const hashOf = (record: TemplateRecord) => contentHash({ d: record.description, p: record.parameters, s: record.steps, l: record.layout, sc: record.schemas, pr: record.prompts });

export function createMockTemplates() {
  const templates = seeds();
  let created = 0;

  const find = (name: string): TemplateRecord => {
    const record = [...templates.entries()].find(([n]) => keyOf(n) === keyOf(name))?.[1];
    if (!record) throw failure(404, 'library_item_not_found', `No hay ninguna plantilla llamada '${name}' en la biblioteca.`);
    return record;
  };
  const nameOf = (name: string): string => [...templates.keys()].find((n) => keyOf(n) === keyOf(name)) ?? name;
  const idsOf = (record: TemplateRecord) => ({ roots: record.steps.map((s) => s.id) });

  function checkNew(name: string): void {
    if (!isValidResourceName(name)) throw new ApiError(400, `El nombre «${name}» no es válido: usa letras, números, «.», «_» o «-».`);
    if ([...templates.keys()].some((n) => keyOf(n) === keyOf(name))) throw failure(409, 'library_name_conflict', `Ya hay una plantilla llamada '${name}' en la biblioteca.`);
  }

  /** Cada `${{ params.x }}` de la plantilla nombra un parámetro declarado (si no, no se guarda). */
  function validate(record: Pick<TemplateRecord, 'steps' | 'parameters' | 'prompts'>): void {
    const declared = new Set(Object.keys(record.parameters?.properties ?? {}));
    const errors: string[] = [];
    const check = (value: JsonValue | undefined, where: string) => {
      for (const name of referencedParams(value)) if (!declared.has(name)) errors.push(`${where}: el parámetro «${name}» no está declarado.`);
    };
    if (record.steps.length === 0) errors.push('La plantilla necesita al menos un step.');
    walk(record.steps, (step) => {
      check(step.properties as JsonValue, `Step «${step.id}»`);
      check(step.inputSchema ?? null, `Step «${step.id}»`);
      check(step.outputSchema ?? null, `Step «${step.id}»`);
    });
    for (const [name, text] of Object.entries(record.prompts)) check(text, `Prompt «${name}»`);
    if (errors.length > 0) throw failure(422, 'invalid_template', errors[0]!, errors);
  }

  const summary = (name: string, record: TemplateRecord): LibraryItemDto => ({
    kind: 'template',
    name,
    file: `${name}.zip`,
    id: record.id,
    ...(record.description ? { description: record.description } : {}),
    updatedAt: record.updatedAt,
    hasSecrets: false,
    steps: countSteps(record.steps),
    parameters: Object.keys(record.parameters?.properties ?? {}),
    requires: requirementsOf(record.steps, record.parameters, Object.keys(record.prompts)),
    sha256: hashOf(record),
    problems: [],
  });
  const nextId = () => `t${String(++created + 100).padStart(31, '1')}`;

  /** Hermanos consecutivos de una misma lista, o 422 `invalid_selection`. */
  function resolveSelection(document: WorkflowDocumentDto, stepIds: string[]): { steps: StepNodeDto[]; ids: string[] } {
    const invalid = (message: string) => failure(422, 'invalid_selection', message);
    const lists: StepNodeDto[][] = [document.steps];
    walk(document.steps, (step) => {
      for (const value of Object.values(step.containers ?? {})) lists.push(...(Array.isArray(value) ? [value] : Object.values(value)));
    });
    const list = lists.find((l) => stepIds.every((id) => l.some((s) => s.id === id)));
    if (!list) throw invalid('La selección debe ser un step o varios hermanos consecutivos de una misma lista.');
    const indexes = stepIds.map((id) => list.findIndex((s) => s.id === id)).sort((a, b) => a - b);
    if (indexes.some((value, i) => i > 0 && value !== indexes[i - 1]! + 1)) throw invalid('Los steps elegidos no son consecutivos.');
    const steps = list.slice(indexes[0], indexes[indexes.length - 1]! + 1);
    return { steps, ids: steps.map((s) => s.id) };
  }

  const referenced = (steps: StepNodeDto[], working: PackageContent) => {
    const schemas = new Set<string>();
    const prompts = new Set<string>();
    walk(steps, (step) => {
      for (const s of [step.inputSchema, step.outputSchema]) if (s) schemas.add(s);
      for (const key of ['systemPrompt', 'userPrompt']) {
        const p = step.properties[key];
        if (typeof p === 'string' && p in working.prompts) prompts.add(p);
      }
    });
    return { schemas: [...schemas], prompts: [...prompts] };
  };

  return {
    list: (): LibraryItemDto[] => [...templates.entries()].sort(([a], [b]) => a.localeCompare(b)).map(([name, record]) => summary(name, record)),

    get(name: string): TemplateDetailDto {
      const record = find(name);
      const carried = Object.keys(record.schemas);
      const requires = requirementsOf(record.steps, record.parameters, Object.keys(record.prompts));
      return {
        manifest: { id: record.id, name: nameOf(name), ...(record.description ? { description: record.description } : {}), updatedAt: record.updatedAt },
        template: { name: nameOf(name), ...(record.description ? { description: record.description } : {}), ...(record.parameters ? { parameters: record.parameters } : {}), steps: record.steps },
        ...(record.layout ? { layout: record.layout } : {}),
        ...(record.parameters ? { parameters: record.parameters } : {}),
        requires,
        schemas: carried,
        prompts: Object.keys(record.prompts),
        sha256: hashOf(record),
        warnings: requires.schemas.filter((s) => !carried.includes(s)).map((s) => `La plantilla nombra el schema «${s}» y no lo lleva: tiene que existir en el paquete.`),
      };
    },

    /** RF-24/25: reemplaza descripción, parámetros, steps y layout; schemas y prompts solo si se envían (como el servidor). */
    save(name: string, content: TemplateContentDto): LibraryItemDto {
      const record = find(name);
      const schemas: Record<string, JsonValue> = content.schemas === undefined ? { ...record.schemas } : {};
      for (const [schema, text] of Object.entries(content.schemas ?? {})) {
        try {
          schemas[schema] = JSON.parse(text) as JsonValue;
        } catch {
          throw failure(422, 'invalid_template', `El schema «${schema}» no es JSON válido.`, [`El schema «${schema}» no es JSON válido.`]);
        }
      }
      const next = { steps: clone(content.steps), parameters: content.parameters && Object.keys(content.parameters.properties ?? {}).length > 0 ? clone(content.parameters) : undefined, prompts: content.prompts === undefined ? { ...record.prompts } : { ...content.prompts } };
      validate(next);
      Object.assign(record, {
        description: content.description || undefined,
        parameters: next.parameters,
        steps: next.steps,
        layout: content.layout ?? undefined,
        schemas,
        prompts: next.prompts,
        updatedAt: new Date().toISOString(),
      });
      return summary(nameOf(name), record);
    },

    remove(name: string): void {
      find(name);
      templates.delete(nameOf(name));
    },

    rename(name: string, newName: string): void {
      const record = find(name);
      if (keyOf(name) !== keyOf(newName)) checkNew(newName);
      templates.delete(nameOf(name));
      templates.set(newName, record);
    },

    /** El mock no lee zips: uno no vacío da una plantilla de un script. Vacío = 422, como un zip ilegible. */
    importItem(size: number, name: string | undefined): LibraryItemDto {
      if (size === 0) throw failure(422, 'invalid-template', 'El fichero no es un zip válido (RN-05): falta manifest.json.');
      const finalName = name ?? 'importada';
      checkNew(finalName);
      const record: TemplateRecord = { id: nextId(), description: 'Importada', updatedAt: new Date().toISOString(), steps: [script('importado', 'return input;')], schemas: {}, prompts: {} };
      templates.set(finalName, record);
      return summary(finalName, record);
    },

    exportItem(name: string): PackageExportDto {
      const record = find(name);
      return { blob: new Blob([JSON.stringify(record)], { type: 'application/zip' }), fileName: `${nameOf(name)}.zip`, requiredVariables: [] };
    },

    suggest(working: PackageContent, request: SuggestTemplateRequest): TemplateSelectionDto {
      const document = request.document ?? working.document;
      const { steps, ids } = resolveSelection(document, request.stepIds);
      const { schemas, prompts } = referenced(steps, working);
      const warnings = [
        ...schemas.filter((s) => !(s in working.schemas)).map((s) => `El schema «${s}» no existe en el paquete: la plantilla no lo llevará.`),
        ...(steps.some((s) => s.dependsOn?.length) ? ['Los dependsOn de la selección se descartan: las plantillas no los admiten.'] : []),
      ];
      return { stepIds: ids, candidates: candidatesOf(steps, Object.keys(working.prompts)), schemas: schemas.filter((s) => s in working.schemas), prompts, warnings };
    },

    createFromSelection(working: PackageContent, request: CreateTemplateRequest): LibraryItemDto {
      const document = request.document ?? working.document;
      if (!isValidResourceName(request.name)) throw new ApiError(400, `El nombre «${request.name}» no es válido: usa letras, números, «.», «_» o «-».`);
      const exists = [...templates.keys()].some((n) => keyOf(n) === keyOf(request.name));
      if (exists && !request.overwrite) throw failure(409, 'library_name_conflict', `Ya hay una plantilla llamada '${request.name}' en la biblioteca.`);
      const { steps, ids } = resolveSelection(document, request.stepIds);
      const candidates = candidatesOf(steps, Object.keys(working.prompts));
      const nameErrors = parameterChoiceErrors(request.parameters);
      const unknown = request.parameters.filter((p) => !candidates.some((c) => c.key === p.key)).map((p) => `La clave «${p.key}» no es candidata a parámetro.`);
      if (nameErrors.length + unknown.length > 0) throw failure(422, 'invalid_template', [...nameErrors, ...unknown][0]!, [...nameErrors, ...unknown]);

      const properties: Record<string, JsonSchema> = {};
      const copy = mapTree(steps, (step, isRoot) => {
        if (isRoot) delete step.dependsOn;
        const escape = (value: JsonValue): JsonValue =>
          typeof value === 'string' ? escapeLiteral(value) : Array.isArray(value) ? value.map(escape) : value && typeof value === 'object' ? Object.fromEntries(Object.entries(value).map(([k, v]) => [k, escape(v)])) : value;
        step.properties = escape(step.properties as JsonValue) as Record<string, JsonValue>;
      });
      for (const choice of request.parameters) {
        const candidate = candidates.find((c) => c.key === choice.key)!;
        const reference = `\${{ params.${choice.name} }}`;
        const description = choice.description || undefined;
        if (candidate.kind === 'contextKey') {
          const key = String(candidate.value);
          const pattern = new RegExp(`(context\\.(?:set|get)\\(\\s*["'])${key.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}(["'])`, 'g');
          walk(copy, (step) => {
            if (typeof step.properties.script === 'string') step.properties.script = step.properties.script.replace(pattern, `$1${reference}$2`);
          });
          properties[choice.name] = { type: 'string', default: key, ...(description ? { description } : {}) };
          continue;
        }
        walk(copy, (step) => {
          if (step.id === candidate.stepId && candidate.property) step.properties[candidate.property] = reference;
        });
        const schema: JsonSchema =
          candidate.kind === 'maxIterations'
            ? { type: 'integer', minimum: 1, default: candidate.value }
            : { type: 'string', default: candidate.value, 'x-editor': candidate.kind };
        properties[choice.name] = { ...schema, ...(description ? { description } : {}) };
      }
      const parameters: JsonSchema | undefined = Object.keys(properties).length > 0 ? { type: 'object', properties, additionalProperties: false } : undefined;

      const refs = referenced(copy, working);
      const roots = new Set(ids);
      const positions: Record<string, XYPosition> = {};
      const origin = { x: Infinity, y: Infinity };
      for (const id of ids) {
        const p = working.layout.positions[id];
        if (p) {
          origin.x = Math.min(origin.x, p.x);
          origin.y = Math.min(origin.y, p.y);
        }
      }
      walk(copy, (step) => {
        const p = working.layout.positions[step.id];
        if (p) positions[step.id] = roots.has(step.id) ? { x: p.x - origin.x, y: p.y - origin.y } : p;
      });
      const record: TemplateRecord = {
        id: exists ? find(request.name).id : nextId(),
        ...(request.description ? { description: request.description } : {}),
        updatedAt: new Date().toISOString(),
        ...(parameters ? { parameters } : {}),
        steps: copy,
        ...(Object.keys(positions).length > 0 ? { layout: { version: 1, positions } } : {}),
        schemas: Object.fromEntries(refs.schemas.filter((s) => s in working.schemas).map((s) => [s, clone(working.schemas[s]!)])),
        prompts: Object.fromEntries(refs.prompts.map((p) => [p, working.prompts[p]!])),
      };
      validate(record);
      const finalName = exists ? nameOf(request.name) : request.name;
      templates.set(finalName, record);
      return summary(finalName, record);
    },

    /**
     * Inserta: valida los valores, sustituye, remapea ids, copia o reutiliza schemas y prompts en la copia de trabajo y anota el
     * origen. `tools`: nombres que existen (undefined = no se comprueban, paquete no confiable).
     */
    instantiate(name: string, working: PackageContent, request: InstantiateTemplateRequest, tools: string[] | undefined): InstantiateTemplateResult {
      const record = find(name);
      const { values, problems } = resolveParams(record.parameters, request.params ?? {});
      if (problems.length > 0) throw failure(422, 'invalid_parameters', problems[0]!.message, problems);
      if (request.prefix !== undefined && request.prefix !== '' && !/^[A-Za-z_][A-Za-z0-9_.-]*$/.test(request.prefix)) throw new ApiError(400, `El prefijo «${request.prefix}» no es válido.`);

      const warnings: string[] = [];
      const missing = new Set<string>();
      let steps = substituteSteps(clone(record.steps), values, (p) => missing.add(p));
      for (const p of missing) warnings.push(`El parámetro opcional «${p}» no tiene valor y se insertó vacío.`);

      // Ids: contra los que trae el cliente y los de la copia de trabajo.
      const taken = new Set<string>(request.existingIds ?? []);
      walk(working.document.steps, (s) => taken.add(s.id));
      const ids = remapIds(steps, request.prefix || undefined, taken);
      steps = renameIds(steps, ids);

      // Recursos: se copian solo los que algún step nombra y la plantilla lleva.
      const resources = { schemas: [] as string[], prompts: [] as string[], reused: [] as string[], renamed: {} as Record<string, string> };
      const place = <T extends JsonValue | string>(kind: 'schemas' | 'prompts', original: string, content: T, store: Record<string, T>): string => {
        const same = (other: T) => JSON.stringify(other) === JSON.stringify(content);
        let target = original;
        for (let n = 2; target in store && !same(store[target]!); n++) target = `${original}_${n}`;
        if (target in store) {
          resources.reused.push(`${kind}/${target}`);
          return target;
        }
        store[target] = content;
        resources[kind].push(target);
        if (target !== original) resources.renamed[`${kind}/${original}`] = target;
        return target;
      };
      const rename = { schemas: new Map<string, string>(), prompts: new Map<string, string>() };
      walk(steps, (step) => {
        for (const field of ['inputSchema', 'outputSchema'] as const) {
          const n = step[field];
          if (!n || !(n in record.schemas)) continue;
          if (!rename.schemas.has(n)) rename.schemas.set(n, place('schemas', n, clone(record.schemas[n]!), working.schemas));
          step[field] = rename.schemas.get(n)!;
        }
        for (const field of ['systemPrompt', 'userPrompt']) {
          const n = step.properties[field];
          if (typeof n !== 'string' || !(n in record.prompts)) continue;
          if (!rename.prompts.has(n)) {
            const text = String(substituteValue(record.prompts[n]!, values, () => undefined) ?? '');
            rename.prompts.set(n, place('prompts', n, text, working.prompts));
          }
          step.properties[field] = rename.prompts.get(n)!;
        }
      });

      // Avisos: perfil y tools que el paquete no tiene.
      const profiles = Object.keys(working.config.Profiles);
      walk(steps, (step) => {
        const profile = step.properties.profileName;
        if (typeof profile === 'string' && profile && !profiles.some((r) => keyOf(r) === keyOf(profile))) {
          warnings.push(`El perfil «${profile}» no existe en la configuración del paquete (perfiles: ${profiles.join(', ') || 'ninguno'}).`);
        }
        const wanted = step.properties.tools;
        if (Array.isArray(wanted) && tools) for (const t of wanted) if (typeof t === 'string' && !tools.includes(t)) warnings.push(`La tool «${t}» no está disponible (hay: ${tools.join(', ') || 'ninguna'}).`);
      });
      if (!tools && requirementsOf(record.steps, record.parameters, []).tools.length > 0) warnings.push('No se han comprobado las tools de la plantilla: el paquete no es de confianza (confía en él para listarlas).');

      // Layout: las raíces desplazadas a (x, y); los anidados, relativos a su padre, tal cual.
      const positions: Record<string, XYPosition> = {};
      const roots = new Set(idsOf(record).roots);
      for (const [oldId, p] of Object.entries(record.layout?.positions ?? {})) {
        const next = ids.get(oldId);
        if (next) positions[next] = roots.has(oldId) ? { x: p.x + (request.x ?? 0), y: p.y + (request.y ?? 0) } : p;
      }

      const stepIds = [...ids.values()];
      (working.templates ??= []).push({ template: nameOf(name), templateId: record.id, sha256: hashOf(record), insertedAt: new Date().toISOString(), stepIds });
      return { steps, stepIds, layout: { version: 1, positions }, resources, warnings };
    },

    /** De qué plantillas vienen los steps: comparado con la biblioteca por id (y si no, por nombre). */
    origins(working: PackageContent): TemplateOriginDto[] {
      return (working.templates ?? []).map((o) => {
        const record = [...templates.values()].find((t) => t.id === o.templateId) ?? [...templates.entries()].find(([n]) => keyOf(n) === keyOf(o.template))?.[1];
        const status = !record ? 'missing' : hashOf(record) === o.sha256 ? 'unchanged' : 'changed';
        return { ...o, status };
      });
    },
  };
}

export type MockTemplates = ReturnType<typeof createMockTemplates>;
