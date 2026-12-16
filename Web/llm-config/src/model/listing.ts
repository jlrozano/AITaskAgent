// Lo que devuelve «consultar modelos» de un proveedor y cómo se cuenta al usuario. Puro y sin React.
import type { ListedModel, ProviderModels } from "../protocol.ts";

export type ListingSource = ProviderModels['source'];
export type SourceKind = ListingSource;

/** Último listado consultado de un proveedor (se conserva en memoria mientras el editor está abierto). */
export interface ProviderListing {
  models: ListedModel[];
  source: ListingSource;
}

const compact = (n: number): string => (n >= 1_000_000 ? `${+(n / 1_000_000).toFixed(1)}M` : n >= 1000 ? `${Math.round(n / 1000)}k` : String(n));
const price = (n: number): string => `$${+n.toFixed(4)}`;

/** Contexto y precios de un modelo listado («128k ctx · $0.15 / $0.6»); vacío si el listado no trae nada de eso. */
export function describeListedModel(m: ListedModel): string {
  const parts: string[] = [];
  if (m.contextWindow !== undefined) parts.push(`${compact(m.contextWindow)} ctx`);
  if (m.inputPricePerMillion !== undefined || m.outputPricePerMillion !== undefined) {
    parts.push(`${m.inputPricePerMillion === undefined ? '?' : price(m.inputPricePerMillion)} / ${m.outputPricePerMillion === undefined ? '?' : price(m.outputPricePerMillion)}`);
  }
  return parts.join(' · ');
}

/** Etiqueta de una opción de listado: el nombre y, si lo hay, su contexto y precios. */
export function listedOptionLabel(m: ListedModel): string {
  const info = describeListedModel(m);
  return info === '' ? m.name : `${m.name}  ·  ${info}`;
}
