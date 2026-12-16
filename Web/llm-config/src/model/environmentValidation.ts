// Validación local del entorno (cruzada: rol → proveedor → modelo). Lo obligatorio y los rangos salen del esquema de cada
// proveedor (`required`, `minimum`, `maximum`, `type`): aquí no hay reglas por tipo de servicio. El servidor vuelve a validar al guardar.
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
  | "default-role-unknown"
  | "default-role-unset"
  | "service-type-unknown";

export interface EnvIssue {
  severity: IssueSeverity;
  code: IssueCode;
  /** uid del proveedor o del rol; `null` para lo global (DefaultRole, FallbackProviders, RoleDefaults). */
  uid: string | null;
  /** `name`, `serviceType`, `prop.<Clave>`, `models.0.name`, `provider`, `fallbacks.1.model`, `inference.options.2`… */
  field: string;
  message: string;
}

type Add = (code: IssueCode, field: string, message: string) => void;

const isNonNegative = (n: number | undefined): boolean => n === undefined || (Number.isFinite(n) && n >= 0);

/** Números de la inferencia contra el esquema: entero si el esquema lo dice, y dentro de `minimum`/`maximum`. */
function numberIssues(inf: InferenceModel, props: readonly SchemaProp[], add: Add, prefix = ""): void {
  for (const prop of props) {
    if (prop.section === "connection" || (prop.kind !== "number" && prop.kind !== "integer")) continue;
    const value = readInferencePath(inf, prop.path.slice("Inference.".length));
    if (typeof value !== "number") continue;
    const field = `${prefix}${propIssueField(prop)}`;
    if (!Number.isFinite(value)) add("number-invalid", field, `${prop.key} debe ser un número.`);
    else if (prop.kind === "integer" && !Number.isInteger(value)) add("number-invalid", field, `${prop.key} debe ser un entero.`);
    else if (prop.min !== undefined && value < prop.min) add("number-invalid", field, `${prop.key} debe ser al menos ${prop.min}.`);
    else if (prop.max !== undefined && value > prop.max) add("number-invalid", field, `${prop.key} no puede pasar de ${prop.max}.`);
  }
}

function optionIssues(inf: InferenceModel, add: Add, prefix = ""): void {
  const seen = new Set<string>();
  inf.options.forEach((row, i) => {
    const key = row.key.trim();
    if (key === "") add("option-key-invalid", `${prefix}inference.options.${i}`, "La opción necesita un nombre.");
    else if (seen.has(key.toLowerCase())) add("option-key-invalid", `${prefix}inference.options.${i}`, `La opción «${key}» está repetida.`);
    seen.add(key.toLowerCase());
  });
}

/**
 * Si el proveedor declara modelos y el nombre no es uno de ellos: error si el servicio no admite modelos propios
 * (`allowsCustomModel: false`) y aviso si los admite. El binder no lo exige; el servidor aplica la misma regla.
 */
function checkTarget(model: EnvModel, row: Pick<FallbackRow, "provider" | "model">, prefix: string, add: Add, warn: Add, owner: string, catalog: readonly ServiceType[]): void {
  if (row.provider === "") {
    add("provider-missing", `${prefix}provider`, `${owner} no tiene proveedor.`);
    return;
  }
  const provider = findProvider(model, row.provider);
  if (!provider) {
    add("provider-unknown", `${prefix}provider`, `${owner} usa el proveedor «${row.provider}», que no existe.`);
    return;
  }
  if (row.model.trim() === "") add("model-missing", `${prefix}model`, `${owner} no tiene modelo.`);
  else if (provider.models.length > 0 && !provider.models.some((m) => sameName(m.name, row.model))) {
    const strict = findServiceType(catalog, effectiveServiceType(provider))?.allowsCustomModel === false;
    (strict ? add : warn)("model-unknown", `${prefix}model`, `${owner} usa el modelo «${row.model}», que el proveedor «${provider.name}» no declara en su lista.`);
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
 * si su `x-scope` incluye `role`, la debe aportar cada rol y fallback que usa el proveedor (o `RoleDefaults`); si no lo incluye,
 * falta en el proveedor. Un valor por defecto del esquema no la exime.
 */
function requiredInference(def: ServiceType): SchemaProp[] {
  return schemaProps(def.schema).filter((p) => p.required && p.section !== "connection");
}

/** Incidencias de lo que un rol o fallback (`supplied`) debe aportar de lo que su proveedor deja a los roles. */
function roleSideIssues(model: EnvModel, provider: ProviderModel, catalog: readonly ServiceType[], supplied: (sub: string) => JsonValue | undefined, add: Add, prefix: string, owner: string): void {
  const def = findServiceType(catalog, effectiveServiceType(provider));
  if (!def) return;
  for (const prop of requiredInference(def)) {
    if (!prop.scopes.includes("role")) continue;
    if (!isBlank(readProviderPath(provider, prop.path))) continue;
    const sub = prop.path.slice("Inference.".length);
    if (isBlank(supplied(sub)) && isBlank(readInferencePath(model.roleDefaults.inference, sub))) {
      add("required-missing", `${prefix}${propIssueField(prop)}`, `Falta ${prop.key}: el servicio «${def.name}» lo exige y ${owner} lo usa sin que el proveedor «${provider.name}» lo tenga (ni «Por defecto»).`);
    }
  }
}

/** Lo que el catálogo del servidor aporta a la validación; sin catálogo no se comprueba. */
export interface ValidationContext {
  /** Los tipos de servicio con su esquema: de él salen las propiedades obligatorias y los rangos. */
  serviceTypes?: readonly ServiceType[];
}

export function validateEnvironment(model: EnvModel, ctx: ValidationContext = {}): EnvIssue[] {
  const issues: EnvIssue[] = [];
  const emit =
    (uid: string | null, severity: IssueSeverity = "error"): Add =>
    (code, field, message) =>
      issues.push({ severity, code, uid, field, message });
  const catalog = ctx.serviceTypes ?? [];

  model.providers.forEach((p, index) => {
    const add = emit(p.uid);
    if (p.name.trim() === "") add("name-empty", "name", "El proveedor necesita un nombre.");
    else if (model.providers.findIndex((o) => sameName(o.name, p.name)) !== index) add("name-duplicate", "name", `Ya hay un proveedor llamado «${p.name}».`);
    const def = catalog.length > 0 ? findServiceType(catalog, effectiveServiceType(p)) : undefined;
    if (def) {
      // Lo obligatorio lo dice el esquema del servicio (`required`, salvo lo que tiene valor por defecto).
      const props = schemaProps(def.schema, "provider");
      for (const prop of schemaProps(def.schema).filter((x) => x.required)) {
        // Una de Inference que el ámbito deja a los roles no se exige al proveedor: la exige cada rol o fallback que lo usa.
        if (prop.section !== "connection" && prop.scopes.includes("role")) continue;
        if (!isBlank(readProviderPath(p, prop.path))) continue;
        add("required-missing", propIssueField(prop), `Falta ${prop.key}: el servicio «${def.name}» lo exige.`);
      }
      numberIssues(p.inference, props, add);
    } else if (catalog.length > 0) {
      const how = p.serviceType.trim() === "" ? `Sin ServiceType se usa el nombre del proveedor («${p.name}»)` : `El ServiceType «${p.serviceType}»`;
      emit(p.uid, "warning")("service-type-unknown", "serviceType", `${how} no es un servicio registrado (${catalog.map((t) => t.name).join(", ")}): el motor no podrá llamarlo.`);
    }
    const names = new Set<string>();
    p.models.forEach((m, i) => {
      if (m.name.trim() === "") add("model-name-empty", `models.${i}.name`, "El modelo necesita un nombre.");
      else if (names.has(m.name.toLowerCase())) add("model-name-duplicate", `models.${i}.name`, `El modelo «${m.name}» está repetido.`);
      names.add(m.name.toLowerCase());
      (["inputPrice", "outputPrice", "cachedInputPrice"] as const).forEach((key) => {
        if (!isNonNegative(m[key])) add("number-invalid", `models.${i}.${key}`, "El precio debe ser un número no negativo.");
      });
    });
    optionIssues(p.inference, add);
  });

  model.roles.forEach((r, index) => {
    const add = emit(r.uid);
    if (r.name.trim() === "") add("name-empty", "name", "El rol necesita un nombre.");
    else if (model.roles.findIndex((o) => sameName(o.name, r.name)) !== index) add("name-duplicate", "name", `Ya hay un rol llamado «${r.name}».`);
    checkTarget(model, r, "", add, emit(r.uid, "warning"), `El rol «${r.name}»`, catalog);
    r.fallbacks.forEach((f, i) => checkTarget(model, f, `fallbacks.${i}.`, add, emit(r.uid, "warning"), `El fallback ${i + 1} de «${r.name}»`, catalog));
    const provider = findProvider(model, r.provider);
    const def = provider ? findServiceType(catalog, effectiveServiceType(provider)) : undefined;
    if (provider && def) {
      numberIssues(r.inference, schemaProps(def.schema, "role"), add);
      roleSideIssues(model, provider, catalog, (sub) => readInferencePath(r.inference, sub), add, "", `el rol «${r.name}»`);
    }
    // Un rol con fallbacks propios no usa los globales; cada fallback aporta su propia `Inference`.
    r.fallbacks.forEach((f, i) => {
      const fp = findProvider(model, f.provider);
      if (fp) roleSideIssues(model, fp, catalog, (sub) => fallbackInferenceValue(f, sub), add, `fallbacks.${i}.`, `el fallback ${i + 1} de «${r.name}»`);
    });
    optionIssues(r.inference, add);
  });

  const addGlobal = emit(null);
  const defaultProps = unionProps(
    model.providers.map((p) => findServiceType(catalog, effectiveServiceType(p))?.schema),
    "role",
  );
  numberIssues(model.roleDefaults.inference, defaultProps, (code, field, message) => addGlobal(code, `roleDefaults.${field}`, message));
  optionIssues(model.roleDefaults.inference, addGlobal, "roleDefaults.");
  model.fallbackProviders.forEach((f, i) => {
    checkTarget(model, f, `fallbackProviders.${i}.`, addGlobal, emit(null, "warning"), `El fallback global ${i + 1}`, catalog);
    const fp = findProvider(model, f.provider);
    // Los fallbacks globales solo los usan los roles sin fallbacks propios; si no hay ninguno, no se usan.
    if (fp && model.roles.some((r) => r.fallbacks.length === 0)) roleSideIssues(model, fp, catalog, (sub) => fallbackInferenceValue(f, sub), addGlobal, `fallbackProviders.${i}.`, `el fallback global ${i + 1}`);
  });
  if (model.defaultRole !== "" && !model.roles.some((r) => sameName(r.name, model.defaultRole))) {
    // Sin roles (configuración recién creada) no puede apuntar mal: es un aviso, no un error que impida guardar.
    emit(null, model.roles.length === 0 ? "warning" : "error")("default-role-unknown", "defaultRole", `El DefaultRole «${model.defaultRole}» no es un rol definido.`);
  } else if (model.defaultRole === "" && model.roles.length > 0) {
    emit(null, "warning")("default-role-unset", "defaultRole", "Sin DefaultRole el motor busca un rol llamado «default».");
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
