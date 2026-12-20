// Operaciones puras sobre el modelo del entorno: altas, bajas, renombrados con arrastre de referencias y usos.
import type { ListedModel } from "../protocol.ts";
import { emptyInference, newUid } from "./environmentMapping.ts";
import type { EnvModel, ModelRow, ProfileModel, ProviderModel } from "./types.ts";

/** El motor compara nombres de proveedor y de perfil sin distinguir mayúsculas (OrdinalIgnoreCase). */
export const sameName = (a: string, b: string): boolean => a.toLowerCase() === b.toLowerCase();

export function uniqueName(base: string, taken: readonly string[]): string {
  if (!taken.some((t) => sameName(t, base))) return base;
  for (let n = 2; ; n++) {
    const candidate = `${base}${n}`;
    if (!taken.some((t) => sameName(t, candidate))) return candidate;
  }
}

/** Alta de un proveedor; `serviceType` es el primero del catálogo del servidor (vacío si no hay). */
export function addProvider(model: EnvModel, serviceType = ''): { model: EnvModel; uid: string } {
  const provider: ProviderModel = {
    uid: newUid('prov'),
    name: uniqueName('NewProvider', model.providers.map((p) => p.name)),
    serviceType,
    baseUrl: '',
    apiVersion: '',
    apiKey: '',
    inference: emptyInference(),
    models: [],
    extra: {},
  };
  return { model: { ...model, providers: [...model.providers, provider] }, uid: provider.uid };
}

export function addProfile(model: EnvModel): { model: EnvModel; uid: string } {
  const first = model.providers[0];
  const profile: ProfileModel = {
    uid: newUid('profile'),
    name: uniqueName('NewProfile', model.profiles.map((r) => r.name)),
    provider: first?.name ?? '',
    model: first?.models[0]?.name ?? '',
    inference: emptyInference(),
    fallbacks: [],
    extra: {},
  };
  return { model: { ...model, profiles: [...model.profiles, profile] }, uid: profile.uid };
}

export function updateProvider(model: EnvModel, uid: string, patch: Partial<ProviderModel>): EnvModel {
  return { ...model, providers: model.providers.map((p) => (p.uid === uid ? { ...p, ...patch } : p)) };
}

export function updateProfile(model: EnvModel, uid: string, patch: Partial<ProfileModel>): EnvModel {
  return { ...model, profiles: model.profiles.map((r) => (r.uid === uid ? { ...r, ...patch } : r)) };
}

/** Renombra el proveedor y todas las referencias que lo nombran (perfiles, fallbacks de perfil y globales). */
export function renameProvider(model: EnvModel, uid: string, name: string): EnvModel {
  const old = model.providers.find((p) => p.uid === uid)?.name;
  if (old === undefined || old === name) return updateProvider(model, uid, { name });
  const retarget = <T extends { provider: string }>(row: T): T => (row.provider === old ? { ...row, provider: name } : row);
  return {
    ...model,
    providers: model.providers.map((p) => (p.uid === uid ? { ...p, name } : p)),
    profiles: model.profiles.map((r) => ({ ...retarget(r), fallbacks: r.fallbacks.map(retarget) })),
    fallbackProviders: model.fallbackProviders.map(retarget),
  };
}

export function renameProfile(model: EnvModel, uid: string, name: string): EnvModel {
  const old = model.profiles.find((r) => r.uid === uid)?.name;
  const next = updateProfile(model, uid, { name });
  return old !== undefined && old !== '' && model.defaultProfile === old ? { ...next, defaultProfile: name } : next;
}

export function removeProfile(model: EnvModel, uid: string): EnvModel {
  return { ...model, profiles: model.profiles.filter((r) => r.uid !== uid) };
}

export interface ProviderUsage {
  /** Nombres de los perfiles que lo usan como proveedor o en sus fallbacks. */
  profiles: string[];
  /** Lo nombra algún elemento de `FallbackProviders` global. */
  inGlobalFallbacks: boolean;
}

export function providerUsage(model: EnvModel, providerName: string): ProviderUsage {
  const profiles = model.profiles
    .filter((r) => sameName(r.provider, providerName) || r.fallbacks.some((f) => sameName(f.provider, providerName)))
    .map((r) => r.name);
  return { profiles, inGlobalFallbacks: model.fallbackProviders.some((f) => sameName(f.provider, providerName)) };
}

export const isProviderInUse = (usage: ProviderUsage): boolean => usage.profiles.length > 0 || usage.inGlobalFallbacks;

/** Borra el proveedor; devuelve `null` (sin cambios) si algo lo referencia: el llamante debe avisar con `providerUsage`. */
export function removeProvider(model: EnvModel, uid: string): EnvModel | null {
  const provider = model.providers.find((p) => p.uid === uid);
  if (!provider) return model;
  if (isProviderInUse(providerUsage(model, provider.name))) return null;
  return { ...model, providers: model.providers.filter((p) => p.uid !== uid) };
}

export const findProvider = (model: EnvModel, name: string): ProviderModel | undefined => model.providers.find((p) => sameName(p.name, name));

export interface MergeModelsResult {
  model: EnvModel;
  /** Modelos del proveedor que la lista no traía y se han añadido a `Models`. */
  added: number;
  /** Total de modelos del proveedor tras la fusión. */
  total: number;
  /** Modelos que se conservan aunque el proveedor no los devuelva (los escribió el usuario o los usa un perfil o fallback). */
  keptOutside: string[];
}

/**
 * Rellena `Models` del proveedor con los que ha devuelto la consulta. Nunca se pierde nada: los modelos ya declarados (con sus
 * precios) se conservan aunque el proveedor no los devuelva, y también los que usa algún perfil o fallback del proveedor, porque
 * quitarlos haría inválida una configuración que lo era (el motor exige que el modelo de un perfil esté en la lista).
 */
/** Entrada de `Models` a partir de lo que devolvió el listado: nombre y, si los trae, los precios por millón. */
export function rowFromListing(listed: ListedModel): ModelRow {
  const row: ModelRow = { name: listed.name, extra: {} };
  if (listed.inputPricePerMillion !== undefined) row.inputPrice = listed.inputPricePerMillion;
  if (listed.outputPricePerMillion !== undefined) row.outputPrice = listed.outputPricePerMillion;
  if (listed.cachedInputPricePerMillion !== undefined) row.cachedInputPrice = listed.cachedInputPricePerMillion;
  return row;
}

/** `row` with the prices it lacks taken from the listing; a price the user wrote is never replaced. */
function withListedPrices(row: ModelRow, listed: ListedModel): ModelRow {
  const fill = rowFromListing(listed);
  const next: ModelRow = { ...row };
  if (next.inputPrice === undefined && fill.inputPrice !== undefined) next.inputPrice = fill.inputPrice;
  if (next.outputPrice === undefined && fill.outputPrice !== undefined) next.outputPrice = fill.outputPrice;
  if (next.cachedInputPrice === undefined && fill.cachedInputPrice !== undefined) next.cachedInputPrice = fill.cachedInputPrice;
  return next;
}

/** Declara un modelo en el proveedor (por nombre) si aún no lo tiene; un modelo ya declarado no se toca. */
export function declareProviderModel(model: EnvModel, providerName: string, row: ModelRow): EnvModel {
  const provider = findProvider(model, providerName);
  if (!provider || row.name.trim() === '' || provider.models.some((m) => sameName(m.name, row.name))) return model;
  return updateProvider(model, provider.uid, { models: [...provider.models, row] });
}

export function mergeProviderModels(model: EnvModel, uid: string, listed: readonly string[], details: readonly ListedModel[] = []): MergeModelsResult {
  const provider = model.providers.find((p) => p.uid === uid);
  if (!provider) return { model, added: 0, total: 0, keptOutside: [] };
  const existing = new Map(provider.models.filter((m) => m.name !== '').map((m) => [m.name.toLowerCase(), m]));
  const rows: ModelRow[] = [];
  const seen = new Set<string>();
  const push = (row: ModelRow) => {
    const key = row.name.toLowerCase();
    if (key === '' || seen.has(key)) return;
    seen.add(key);
    rows.push(row);
  };
  let added = 0;
  for (const name of listed) {
    const known = existing.get(name.toLowerCase());
    if (!known) added++;
    const detail = details.find((d) => d.name === name);
    // A model already declared keeps the user's prices; only the prices it lacks are filled from the listing.
    push(known && detail ? withListedPrices(known, detail) : known ?? (detail ? rowFromListing(detail) : { name, extra: {} }));
  }
  const listedKeys = new Set(listed.map((n) => n.toLowerCase()));
  const keptOutside: string[] = [];
  for (const row of provider.models) {
    if (row.name !== '' && !listedKeys.has(row.name.toLowerCase())) {
      push(row);
      keptOutside.push(row.name);
    }
  }
  const targets = [
    ...model.profiles.flatMap((r) => [{ provider: r.provider, model: r.model }, ...r.fallbacks]),
    ...model.fallbackProviders,
  ];
  for (const target of targets) {
    if (sameName(target.provider, provider.name) && target.model.trim() !== '' && !seen.has(target.model.toLowerCase())) {
      push({ name: target.model, extra: {} });
      keptOutside.push(target.model);
      added++;
    }
  }
  return { model: updateProvider(model, uid, { models: rows }), added, total: rows.length, keptOutside };
}
