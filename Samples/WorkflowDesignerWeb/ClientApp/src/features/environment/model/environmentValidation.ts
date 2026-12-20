// Validación local del entorno (cruzada: perfil → proveedor → modelo). Las reglas replican las de arranque de
// docs/guides/configuration.md («Startup validation»); el backend vuelve a validar al guardar.
import type { ServiceTypeDto } from '../../../api/types';
import { findProvider, sameName } from './environmentOps';
import { findServiceType, isEmptyValue, readProviderPath, requiredIssueField, schemaProps } from './providerSchema';
import type { EnvModel, FallbackRow, InferenceModel, McpServerModel } from './types';

export type IssueSeverity = 'error' | 'warning';
export type IssueCode =
  | 'name-empty'
  | 'name-duplicate'
  | 'base-url-missing'
  | 'required-missing'
  | 'model-name-empty'
  | 'model-name-duplicate'
  | 'number-invalid'
  | 'option-key-invalid'
  | 'provider-missing'
  | 'provider-unknown'
  | 'model-missing'
  | 'model-unknown'
  | 'default-profile-unknown'
  | 'default-profile-unset'
  | 'storage-type-invalid'
  | 'storage-directory-missing'
  | 'mcp-name-empty'
  | 'mcp-name-duplicate'
  | 'mcp-transport-invalid'
  | 'mcp-command-missing'
  | 'mcp-url-missing'
  | 'mcp-multiple'
  | 'timeout-invalid'
  | 'timeout-unknown-type'
  | 'service-type-unknown';

export interface EnvIssue {
  severity: IssueSeverity;
  code: IssueCode;
  /** uid del proveedor o del perfil; `null` para lo global (DefaultProfile, FallbackProviders). */
  uid: string | null;
  /** `name`, `baseUrl`, `apiKey`, `models.0.name`, `inference.temperature`, `provider`, `fallbacks.1.model`… */
  field: string;
  message: string;
}

const isNonNegative = (n: number | undefined): boolean => n === undefined || (Number.isFinite(n) && n >= 0);

function inferenceIssues(inf: InferenceModel, add: (code: IssueCode, field: string, message: string) => void, prefix = ''): void {
  const base = (field: string) => `${prefix}${field}`;
  if (!isNonNegative(inf.temperature)) add('number-invalid', base('inference.temperature'), 'La temperatura debe ser un número no negativo.');
  if (inf.topP !== undefined && !(inf.topP >= 0 && inf.topP <= 1)) add('number-invalid', base('inference.topP'), 'topP debe estar entre 0 y 1.');
  if (inf.maxTokens !== undefined && !(Number.isInteger(inf.maxTokens) && inf.maxTokens >= 1)) {
    add('number-invalid', base('inference.maxTokens'), 'maxTokens debe ser un entero mayor que 0.');
  }
  if (!isNonNegative(inf.requestTimeoutSeconds)) add('number-invalid', base('inference.requestTimeoutSeconds'), 'El timeout debe ser un número no negativo (0 lo desactiva).');
  if (!isNonNegative(inf.streamingInactivityTimeoutSeconds)) {
    add('number-invalid', base('inference.streamingInactivityTimeoutSeconds'), 'La espera de inactividad debe ser un número no negativo (0 la desactiva).');
  }
  const seen = new Set<string>();
  inf.options.forEach((row, i) => {
    const key = row.key.trim();
    if (key === '') add('option-key-invalid', base(`inference.options.${i}`), 'La opción necesita un nombre.');
    else if (seen.has(key.toLowerCase())) add('option-key-invalid', base(`inference.options.${i}`), `La opción «${key}» está repetida.`);
    seen.add(key.toLowerCase());
  });
}

/** Si el proveedor declara modelos, el nombre debe ser uno de ellos; si no declara ninguno, solo debe existir el texto. */
function checkTarget(
  model: EnvModel,
  row: Pick<FallbackRow, 'provider' | 'model'>,
  prefix: string,
  add: (code: IssueCode, field: string, message: string) => void,
  owner: string,
): void {
  if (row.provider === '') {
    add('provider-missing', `${prefix}provider`, `${owner} no tiene proveedor.`);
    return;
  }
  const provider = findProvider(model, row.provider);
  if (!provider) {
    add('provider-unknown', `${prefix}provider`, `${owner} usa el proveedor «${row.provider}», que no existe.`);
    return;
  }
  if (row.model.trim() === '') add('model-missing', `${prefix}model`, `${owner} no tiene modelo.`);
  else if (provider.models.length > 0 && !provider.models.some((m) => sameName(m.name, row.model))) {
    add('model-unknown', `${prefix}model`, `${owner} usa el modelo «${row.model}», que el proveedor «${provider.name}» no declara.`);
  }
}

export const STORE_TYPES = {
  context: ['memory', 'file'],
  conversation: ['memory', 'file', 'yaml'],
} as const;
export const MCP_TRANSPORTS = ['Stdio', 'StreamableHttp', 'Sse'] as const;

type Add = (code: IssueCode, field: string, message: string) => void;

function storageIssues(model: EnvModel, add: Add): void {
  const stores = [
    { key: 'context', label: 'contexto', store: model.storage.context, allowed: STORE_TYPES.context },
    { key: 'conversation', label: 'conversación', store: model.storage.conversation, allowed: STORE_TYPES.conversation },
  ] as const;
  for (const { key, label, store, allowed } of stores) {
    if (!(allowed as readonly string[]).includes(store.type)) {
      add('storage-type-invalid', `storage.${key}.type`, `El tipo «${store.type}» no vale para el almacén de ${label} (${allowed.join(', ')}).`);
    } else if (store.type !== 'memory' && store.directory.trim() === '') {
      add('storage-directory-missing', `storage.${key}.directory`, `El almacén de ${label} es de tipo «${store.type}» y necesita una carpeta.`);
    }
  }
}

function secretKeyIssues(rows: McpServerModel['environment'], prefix: string, add: Add): void {
  const seen = new Set<string>();
  rows.forEach((row, i) => {
    const key = row.key.trim();
    if (key === '') add('option-key-invalid', `${prefix}.${i}`, 'Falta el nombre.');
    else if (seen.has(key.toLowerCase())) add('option-key-invalid', `${prefix}.${i}`, `«${key}» está repetido.`);
    seen.add(key.toLowerCase());
  });
}

function mcpIssues(model: EnvModel, emit: (uid: string | null, severity?: IssueSeverity) => Add): void {
  model.mcp.forEach((server, index) => {
    const add = emit(server.uid);
    if (server.name.trim() === '') add('mcp-name-empty', 'name', 'El servidor MCP necesita un nombre.');
    else if (model.mcp.findIndex((o) => sameName(o.name.trim(), server.name.trim())) !== index) add('mcp-name-duplicate', 'name', `Ya hay un servidor MCP llamado «${server.name}».`);
    if (!(MCP_TRANSPORTS as readonly string[]).includes(server.transport)) {
      add('mcp-transport-invalid', 'transport', `El transporte «${server.transport}» no es válido (${MCP_TRANSPORTS.join(', ')}).`);
    } else if (server.transport === 'Stdio') {
      if (server.command.trim() === '') add('mcp-command-missing', 'command', 'Un servidor Stdio necesita un comando.');
    } else if (server.url.trim() === '') {
      add('mcp-url-missing', 'url', `Un servidor ${server.transport} necesita una URL.`);
    }
    if (server.timeoutSeconds !== undefined && !(Number.isFinite(server.timeoutSeconds) && server.timeoutSeconds > 0)) {
      add('number-invalid', 'timeoutSeconds', 'El timeout debe ser un número mayor que 0.');
    }
    secretKeyIssues(server.environment, 'environment', add);
    secretKeyIssues(server.headers, 'headers', add);
  });
  if (model.mcp.length > 1) {
    emit(null, 'warning')('mcp-multiple', 'mcp', 'Hay más de un servidor MCP, pero el framework solo usa el primero registrado; los demás no tendrán efecto.');
  }
}

/** Lo que el catálogo del servidor aporta a la validación; lo que falta no se comprueba. */
export interface ValidationContext {
  /** `ServiceType` registrados en el motor. */
  serviceTypes?: readonly string[];
  /** Tags de step registrados. */
  stepTags?: readonly string[];
  /** Tope de un límite de tiempo (segundos); por defecto 86400. */
  maxSeconds?: number;
  /** Los tipos de servicio con su esquema: de él salen las propiedades obligatorias de un proveedor. */
  serviceTypeDefs?: readonly ServiceTypeDto[];
}

export const DEFAULT_MAX_TIMEOUT_SECONDS = 86400;

/** El motor resuelve `ServiceType` por nombre exacto o, si no, por un nombre registrado que lo contenga (sin mayúsculas). */
export function isKnownServiceType(type: string, known: readonly string[]): boolean {
  const wanted = type.trim().toLowerCase();
  return known.some((k) => k.toLowerCase() === wanted) || known.some((k) => k.toLowerCase().includes(wanted));
}

function timeoutIssues(model: EnvModel, ctx: ValidationContext, emit: (uid: string | null, severity?: IssueSeverity) => Add): void {
  const add = emit(null);
  const warn = emit(null, 'warning');
  const max = ctx.maxSeconds ?? DEFAULT_MAX_TIMEOUT_SECONDS;
  const check = (field: string, label: string, value: number | undefined) => {
    if (value === undefined) return;
    if (!Number.isInteger(value) || value < 1 || value > max) add('timeout-invalid', field, `${label}: un número entero de segundos entre 1 y ${max}.`);
  };
  check('timeouts.workflow', 'Límite del workflow', model.timeouts.workflow);
  check('timeouts.step', 'Límite por step', model.timeouts.step);
  check('timeouts.tool', 'Límite por llamada a herramienta', model.timeouts.tool);
  for (const [tag, seconds] of Object.entries(model.timeouts.steps)) {
    check(`timeouts.steps.${tag}`, `Límite de ${tag}`, seconds);
    if (seconds !== undefined && ctx.stepTags && !ctx.stepTags.includes(tag)) {
      warn('timeout-unknown-type', `timeouts.steps.${tag}`, `«${tag}» no es un tipo de step registrado en este motor: el límite no se aplicará a nada.`);
    }
  }
}

export function validateEnvironment(model: EnvModel, ctx: ValidationContext = {}): EnvIssue[] {
  const issues: EnvIssue[] = [];
  const emit =
    (uid: string | null, severity: IssueSeverity = 'error') =>
    (code: IssueCode, field: string, message: string) =>
      issues.push({ severity, code, uid, field, message });

  model.providers.forEach((p, index) => {
    const add = emit(p.uid);
    if (p.name.trim() === '') add('name-empty', 'name', 'El proveedor necesita un nombre.');
    else if (model.providers.findIndex((o) => sameName(o.name, p.name)) !== index) add('name-duplicate', 'name', `Ya hay un proveedor llamado «${p.name}».`);
    const def = ctx.serviceTypeDefs ? findServiceType(ctx.serviceTypeDefs, p.serviceType.trim() === '' ? p.name : p.serviceType) : undefined;
    if (def?.schema) {
      // Lo obligatorio lo dice el esquema del servicio (`required`, salvo lo que tiene valor por defecto): claude-code no pide BaseUrl.
      for (const prop of schemaProps(def.schema, 'provider').filter((x) => x.required)) {
        const value = readProviderPath(p, prop.path);
        if (!isEmptyValue(value) && !(typeof value === 'string' && value.trim() === '')) continue;
        if (prop.path === 'BaseUrl') add('base-url-missing', 'baseUrl', 'Falta la BaseUrl (el motor no arranca sin ella).');
        else add('required-missing', requiredIssueField(prop), `Falta ${prop.key}: el servicio «${def.name}» lo exige.`);
      }
    } else if (p.baseUrl.trim() === '') add('base-url-missing', 'baseUrl', 'Falta la BaseUrl (el motor no arranca sin ella).');
    if (ctx.serviceTypes && ctx.serviceTypes.length > 0) {
      const type = p.serviceType.trim() === '' ? p.name : p.serviceType;
      if (!isKnownServiceType(type, ctx.serviceTypes)) {
        const how = p.serviceType.trim() === '' ? `Sin ServiceType se usa el nombre del proveedor («${p.name}»)` : `El ServiceType «${p.serviceType}»`;
        emit(p.uid, 'warning')('service-type-unknown', 'serviceType', `${how} no es un servicio registrado (${ctx.serviceTypes.join(', ')}): el motor no podrá llamarlo.`);
      }
    }
    const names = new Set<string>();
    p.models.forEach((m, i) => {
      if (m.name.trim() === '') add('model-name-empty', `models.${i}.name`, 'El modelo necesita un nombre.');
      else if (names.has(m.name.toLowerCase())) add('model-name-duplicate', `models.${i}.name`, `El modelo «${m.name}» está repetido.`);
      names.add(m.name.toLowerCase());
      (['inputPrice', 'outputPrice', 'cachedInputPrice'] as const).forEach((key) => {
        if (!isNonNegative(m[key])) add('number-invalid', `models.${i}.${key}`, 'El precio debe ser un número no negativo.');
      });
    });
    inferenceIssues(p.inference, add);
  });

  model.profiles.forEach((r, index) => {
    const add = emit(r.uid);
    if (r.name.trim() === '') add('name-empty', 'name', 'El perfil necesita un nombre.');
    else if (model.profiles.findIndex((o) => sameName(o.name, r.name)) !== index) add('name-duplicate', 'name', `Ya hay un perfil llamado «${r.name}».`);
    checkTarget(model, r, '', add, `El perfil «${r.name}»`);
    r.fallbacks.forEach((f, i) => checkTarget(model, f, `fallbacks.${i}.`, add, `El fallback ${i + 1} de «${r.name}»`));
    inferenceIssues(r.inference, add);
  });

  inferenceIssues(model.profileDefaults.inference, emit(null), 'profileDefaults.');

  const addGlobal = emit(null);
  model.fallbackProviders.forEach((f, i) => checkTarget(model, f, `fallbackProviders.${i}.`, addGlobal, `El fallback global ${i + 1}`));
  if (model.defaultProfile !== '' && !model.profiles.some((r) => sameName(r.name, model.defaultProfile))) {
    // Una configuración sin perfiles (la de un paquete recién creado lleva `DefaultProfile: default`) no puede apuntar mal: es un aviso, no
    // un error que impida guardar sin decir qué falla.
    emit(null, model.profiles.length === 0 ? 'warning' : 'error')('default-profile-unknown', 'defaultProfile', `El DefaultProfile «${model.defaultProfile}» no es un perfil definido.`);
  } else if (model.defaultProfile === '' && model.profiles.length > 0) {
    emit(null, 'warning')('default-profile-unset', 'defaultProfile', 'Sin DefaultProfile el motor busca un perfil llamado «default».');
  }
  storageIssues(model, addGlobal);
  mcpIssues(model, emit);
  timeoutIssues(model, ctx, emit);
  return issues;
}

export const hasErrors = (issues: readonly EnvIssue[]): boolean => issues.some((i) => i.severity === 'error');

/** Mensaje de la primera incidencia de un campo (o de cualquiera bajo un prefijo si `prefix`). */
export function issueFor(issues: readonly EnvIssue[], uid: string | null, field: string, prefix = false): string | null {
  const found = issues.find((i) => i.uid === uid && (prefix ? i.field.startsWith(field) : i.field === field));
  return found ? found.message : null;
}

