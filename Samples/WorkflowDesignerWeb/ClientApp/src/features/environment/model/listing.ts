// Lo que devuelve «consultar modelos» de un proveedor y cómo se cuenta al usuario. Puro y sin React.
import type { ProviderModelDto, ProviderModelsDto } from '../../../api/types';

export type ListingSource = ProviderModelsDto['source'];

/** Último listado consultado de un proveedor (se conserva en memoria mientras el editor está abierto). */
export interface ProviderListing {
  models: ProviderModelDto[];
  source: ListingSource;
}

/** De dónde sale la lista, para frases como «12 modelos (…)». */
export function describeSource(source: ListingSource): string {
  switch (source) {
    case 'api':
      return 'consultados ahora al proveedor';
    case 'cache':
      return 'de la caché de una consulta reciente';
    case 'builtin':
      return 'lista fija del servicio: no se preguntó a nadie';
  }
}

const compact = (n: number): string => (n >= 1_000_000 ? `${+(n / 1_000_000).toFixed(1)}M` : n >= 1000 ? `${Math.round(n / 1000)}k` : String(n));
const price = (n: number): string => `$${+n.toFixed(4)}`;

/** Contexto y precios de un modelo listado («128k ctx · $0.15 / $0.6»); vacío si el listado no trae nada de eso. */
export function describeListedModel(m: ProviderModelDto): string {
  const parts: string[] = [];
  if (m.contextWindow !== undefined) parts.push(`${compact(m.contextWindow)} ctx`);
  if (m.inputPricePerMillion !== undefined || m.outputPricePerMillion !== undefined) {
    parts.push(`${m.inputPricePerMillion === undefined ? '?' : price(m.inputPricePerMillion)} / ${m.outputPricePerMillion === undefined ? '?' : price(m.outputPricePerMillion)}`);
  }
  return parts.join(' · ');
}

/** Etiqueta de una opción de listado: el nombre y, si lo hay, su contexto y precios. */
export function listedOptionLabel(m: ProviderModelDto): string {
  const info = describeListedModel(m);
  return info === '' ? m.name : `${m.name}  ·  ${info}`;
}
