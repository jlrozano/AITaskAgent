// Validación local del entorno (cruzada: perfil → proveedor → modelo). Lo obligatorio y los rangos salen del esquema de cada
// proveedor (`required`, `minimum`, `maximum`, `type`): aquí no hay reglas por tipo de servicio. El servidor vuelve a validar al guardar.
import { defaultLabels, fmt, type Labels } from "../labels.ts";
import type { ServiceType } from "../protocol.ts";
import { findProvider, sameName } from "./environmentOps.ts";
import { effectiveServiceType, findServiceType, isEmptyValue, isKnownServiceType, propIssueField, readInferencePath, readProviderPath, schemaProps, unionProps, type SchemaProp } from "./providerSchema.ts";
import type { EnvModel, FallbackRow, InferenceModel, ProviderModel } from "./types.ts";
import type { JsonValue } from "../protocol.ts";

export type IssueSeverity = "error" | "warning";
export type IssueCode =
  | "name-empty"
  | "name-duplicate"
  | "required-missing"
  | "model-name-empty"
  | "model-name-duplicate"
  | "number-invalid"
  | "option-key-invalid"
  | "provider-missing"
  | "provider-unknown"
  | "model-missing"
  | "model-unknown"
  | "default-profile-unknown"
  | "default-profile-unset"
  | "service-type-unknown";

export interface EnvIssue {
  severity: IssueSeverity;
  code: IssueCode;
  /** uid del proveedor o del perfil; `null` para lo global (DefaultProfile, FallbackProviders, ProfileDefaults). */
  uid: string | null;
  /** `name`, `serviceType`, `prop.<Clave>`, `models.0.name`, `provider`, `fallbacks.1.model`, `inference.options.2`… */
  field: string;
  message: string;
}

type Add = (code: IssueCode, field: string, message: string) => void;

const isNonNegative = (n: number | undefined): boolean => n === undefined || (Number.isFinite(n) && n >= 0);

/** Números de la inferencia contra el esquema: entero si el esquema lo dice, y dentro de `minimum`/`maximum`. */
function numberIssues(inf: InferenceModel, props: readonly SchemaProp[], add: Add, l: Labels, prefix = ""): void {
  for (const prop of props) {
    if (prop.section === "connection" || (prop.kind !== "number" && prop.kind !== "integer")) continue;
    const value = readInferencePath(inf, prop.path.slice("Inference.".length));
    if (typeof value !== "number") continue;
    const field = `${prefix}${propIssueField(prop)}`;
    if (!Number.isFinite(value)) add("number-invalid", field, fmt(l.issueNotANumber, prop.key));
    else if (prop.kind === "integer" && !Number.isInteger(value)) add("number-invalid", field, fmt(l.issueNotAnInteger, prop.key));
    else if (prop.min !== undefined && value < prop.min) add("number-invalid", field, fmt(l.issueBelowMin, prop.key, prop.min));
    else if (prop.max !== undefined && value > prop.max) add("number-invalid", field, fmt(l.issueAboveMax, prop.key, prop.max));
  }
}

function optionIssues(inf: InferenceModel, add: Add, l: Labels, prefix = ""): void {
  const seen = new Set<string>();
  inf.options.forEach((row, i) => {
    const key = row.key.trim();
    if (key === "") add("option-key-invalid", `${prefix}inference.options.${i}`, l.issueOptionNameEmpty);
    else if (seen.has(key.toLowerCase())) add("option-key-invalid", `${prefix}inference.options.${i}`, fmt(l.issueOptionDuplicate, key));
    seen.add(key.toLowerCase());
  });
}

/**
 * Si el proveedor declara modelos y el nombre no es uno de ellos: error si el servicio no admite modelos propios
 * (`allowsCustomModel: false`) y aviso si los admite. El binder no lo exige; el servidor aplica la misma regla.
 */
function checkTarget(model: EnvModel, row: Pick<FallbackRow, "provider" | "model">, prefix: string, add: Add, warn: Add, owner: string, catalog: readonly ServiceType[], l: Labels): void {
  if (row.provider === "") {
    add("provider-missing", `${prefix}provider`, fmt(l.issueNoProvider, owner));
    return;
  }
  const provider = findProvider(model, row.provider);
  if (!provider) {
    add("provider-unknown", `${prefix}provider`, fmt(l.issueProviderUnknown, owner, row.provider));
    return;
  }
  if (row.model.trim() === "") add("model-missing", `${prefix}model`, fmt(l.issueNoModel, owner));
  else if (provider.models.length > 0 && !provider.models.some((m) => sameName(m.name, row.model))) {
    const strict = findServiceType(catalog, effectiveServiceType(provider))?.allowsCustomModel === false;
    (strict ? add : warn)("model-unknown", `${prefix}model`, fmt(l.issueModelUnknown, owner, row.model, provider.name));
  }
}

const isBlank = (value: JsonValue | undefined): boolean => isEmptyValue(value) || (typeof value === "string" && value.trim() === "");

/** `Inference` de un fallback (vive en su `extra`): el valor de una ruta como `MaxTokens` o `Options.num_ctx`, sin distinguir mayúsculas. */
function fallbackInferenceValue(row: FallbackRow, sub: string): JsonValue | undefined {
  const lower = (o: { [k: string]: JsonValue }, key: string): JsonValue | undefined => o[Object.keys(o).find((k) => k.toLowerCase() === key.toLowerCase()) ?? ""];
  const raw = lower(row.extra, "Inference");
  if (typeof raw !== "object" || raw === null || Array.isArray(raw)) return undefined;
  if (sub.startsWith("Options.")) {
    const options = lower(raw, "Options");
    return typeof options === "object" && options !== null && !Array.isArray(options) ? lower(options, sub.slice("Options.".length)) : undefined;
  }
  return lower(raw, sub);
}

/**
 * Regla del binder del framework (LlmProviderSchemaBinder): una propiedad de `Inference` obligatoria que el proveedor no tiene,
 * si su `x-scope` incluye `profile`, la debe aportar cada perfil y fallback que usa el proveedor (o `ProfileDefaults`); si no lo incluye,
 * falta en el proveedor. Un valor por defecto del esquema no la exime.
 */
function requiredInference(def: ServiceType): SchemaProp[] {
  return schemaProps(def.schema).filter((p) => p.required && p.section !== "connection");
}

/** Incidencias de lo que un perfil o fallback (`supplied`) debe aportar de lo que su proveedor deja a los perfiles. */
function profileSideIssues(model: EnvModel, provider: ProviderModel, catalog: readonly ServiceType[], supplied: (sub: string) => JsonValue | undefined, add: Add, prefix: string, owner: string, l: Labels): void {
  const def = findServiceType(catalog, effectiveServiceType(provider));
  if (!def) return;
  for (const prop of requiredInference(def)) {
    if (!prop.scopes.includes("profile")) continue;
    if (!isBlank(readProviderPath(provider, prop.path))) continue;
    const sub = prop.path.slice("Inference.".length);
    if (isBlank(supplied(sub)) && isBlank(readInferencePath(model.profileDefaults.inference, sub))) {
      add("required-missing", `${prefix}${propIssueField(prop)}`, fmt(l.issueRequiredForUser, prop.key, def.name, owner, provider.name));
    }
  }
}

/** Lo que el catálogo del servidor aporta a la validación; sin catálogo no se comprueba. */
export interface ValidationContext {
  /** Los tipos de servicio con su esquema: de él salen las propiedades obligatorias y los rangos. */
  serviceTypes?: readonly ServiceType[];
  /** Textos de los mensajes (`issue*`), en inglés por defecto (`labelsEs` para español); admite el juego entero de `labels` del editor. */
  labels?: Partial<Labels>;
}

export function validateEnvironment(model: EnvModel, ctx: ValidationContext = {}): EnvIssue[] {
  const issues: EnvIssue[] = [];
  const l: Labels = { ...defaultLabels, ...ctx.labels };
  const emit =
    (uid: string | null, severity: IssueSeverity = "error"): Add =>
    (code, field, message) =>
      issues.push({ severity, code, uid, field, message });
  const catalog = ctx.serviceTypes ?? [];

  model.providers.forEach((p, index) => {
    const add = emit(p.uid);
    if (p.name.trim() === "") add("name-empty", "name", l.issueProviderNameEmpty);
    else if (model.providers.findIndex((o) => sameName(o.name, p.name)) !== index) add("name-duplicate", "name", fmt(l.issueProviderNameDuplicate, p.name));
    const def = catalog.length > 0 ? findServiceType(catalog, effectiveServiceType(p)) : undefined;
    if (def) {
      // Lo obligatorio lo dice el esquema del servicio (`required`, salvo lo que tiene valor por defecto).
      const props = schemaProps(def.schema, "provider");
      for (const prop of schemaProps(def.schema).filter((x) => x.required)) {
        // Una de Inference que el ámbito deja a los perfiles no se exige al proveedor: la exige cada perfil o fallback que lo usa.
        if (prop.section !== "connection" && prop.scopes.includes("profile")) continue;
        if (!isBlank(readProviderPath(p, prop.path))) continue;
        add("required-missing", propIssueField(prop), fmt(l.issueRequired, prop.key, def.name));
      }
      numberIssues(p.inference, props, add, l);
    } else if (catalog.length > 0) {
      const known = catalog.map((t) => t.name).join(", ");
      const message = p.serviceType.trim() === "" ? fmt(l.issueServiceTypeFromName, p.name, known) : fmt(l.issueServiceTypeUnknown, p.serviceType, known);
      emit(p.uid, "warning")("service-type-unknown", "serviceType", message);
    }
    const names = new Set<string>();
    p.models.forEach((m, i) => {
      if (m.name.trim() === "") add("model-name-empty", `models.${i}.name`, l.issueModelNameEmpty);
      else if (names.has(m.name.toLowerCase())) add("model-name-duplicate", `models.${i}.name`, fmt(l.issueModelNameDuplicate, m.name));
      names.add(m.name.toLowerCase());
      (["inputPrice", "outputPrice", "cachedInputPrice"] as const).forEach((key) => {
        if (!isNonNegative(m[key])) add("number-invalid", `models.${i}.${key}`, l.issuePriceInvalid);
      });
    });
    optionIssues(p.inference, add, l);
  });

  model.profiles.forEach((r, index) => {
    const add = emit(r.uid);
    if (r.name.trim() === "") add("name-empty", "name", l.issueProfileNameEmpty);
    else if (model.profiles.findIndex((o) => sameName(o.name, r.name)) !== index) add("name-duplicate", "name", fmt(l.issueProfileNameDuplicate, r.name));
    checkTarget(model, r, "", add, emit(r.uid, "warning"), fmt(l.issueOwnerProfile, r.name), catalog, l);
    r.fallbacks.forEach((f, i) => checkTarget(model, f, `fallbacks.${i}.`, add, emit(r.uid, "warning"), fmt(l.issueOwnerFallback, i + 1, r.name), catalog, l));
    const provider = findProvider(model, r.provider);
    const def = provider ? findServiceType(catalog, effectiveServiceType(provider)) : undefined;
    if (provider && def) {
      numberIssues(r.inference, schemaProps(def.schema, "profile"), add, l);
      profileSideIssues(model, provider, catalog, (sub) => readInferencePath(r.inference, sub), add, "", fmt(l.issueOwnerProfileMid, r.name), l);
    }
    // Un perfil con fallbacks propios no usa los globales; cada fallback aporta su propia `Inference`.
    r.fallbacks.forEach((f, i) => {
      const fp = findProvider(model, f.provider);
      if (fp) profileSideIssues(model, fp, catalog, (sub) => fallbackInferenceValue(f, sub), add, `fallbacks.${i}.`, fmt(l.issueOwnerFallbackMid, i + 1, r.name), l);
    });
    optionIssues(r.inference, add, l);
  });

  const addGlobal = emit(null);
  const defaultProps = unionProps(
    model.providers.map((p) => findServiceType(catalog, effectiveServiceType(p))?.schema),
    "profile",
  );
  numberIssues(model.profileDefaults.inference, defaultProps, (code, field, message) => addGlobal(code, `profileDefaults.${field}`, message), l);
  optionIssues(model.profileDefaults.inference, addGlobal, l, "profileDefaults.");
  model.fallbackProviders.forEach((f, i) => {
    checkTarget(model, f, `fallbackProviders.${i}.`, addGlobal, emit(null, "warning"), fmt(l.issueOwnerGlobalFallback, i + 1), catalog, l);
    const fp = findProvider(model, f.provider);
    // Los fallbacks globales solo los usan los perfiles sin fallbacks propios; si no hay ninguno, no se usan.
    if (fp && model.profiles.some((r) => r.fallbacks.length === 0)) profileSideIssues(model, fp, catalog, (sub) => fallbackInferenceValue(f, sub), addGlobal, `fallbackProviders.${i}.`, fmt(l.issueOwnerGlobalFallbackMid, i + 1), l);
  });
  if (model.defaultProfile !== "" && !model.profiles.some((r) => sameName(r.name, model.defaultProfile))) {
    // Sin perfiles (configuración recién creada) no puede apuntar mal: es un aviso, no un error que impida guardar.
    emit(null, model.profiles.length === 0 ? "warning" : "error")("default-profile-unknown", "defaultProfile", fmt(l.issueDefaultProfileUnknown, model.defaultProfile));
  } else if (model.defaultProfile === "" && model.profiles.length > 0) {
    emit(null, "warning")("default-profile-unset", "defaultProfile", l.issueDefaultProfileUnset);
  }
  return issues;
}

export const hasErrors = (issues: readonly EnvIssue[]): boolean => issues.some((i) => i.severity === "error");

/** Mensaje de la primera incidencia de un campo (o de cualquiera bajo un prefijo si `prefix`). */
export function issueFor(issues: readonly EnvIssue[], uid: string | null, field: string, prefix = false): string | null {
  const found = issues.find((i) => i.uid === uid && (prefix ? i.field.startsWith(field) : i.field === field));
  return found ? found.message : null;
}

export { isKnownServiceType };
