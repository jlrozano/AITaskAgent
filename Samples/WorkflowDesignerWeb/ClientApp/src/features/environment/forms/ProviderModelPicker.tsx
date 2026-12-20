import { useMemo } from 'react';
import { Button, Combobox, Field } from '../../../shared/ui';
import { useCatalogOptional } from '../../../state';
import { findProvider, rowFromListing } from '../model/environmentOps';
import { describeSource, listedOptionLabel } from '../model/listing';
import { effectiveServiceType } from '../model/autoModels';
import { findServiceType } from '../model/providerSchema';
import type { EnvModel } from '../model/types';
import { useProviderListings } from '../useProviderListings';

export interface ProviderModelPickerProps {
  model: EnvModel;
  value: { provider: string; model: string };
  onChange: (value: { provider: string; model: string }) => void;
  labels: { provider: string; model: string };
  errors?: { provider?: string | null; model?: string | null };
}

/** Opciones del select de proveedores; si el valor actual no existe se añade marcado, para reflejar lo que hay guardado. */
function providerOptions(values: string[], current: string): { value: string; label: string }[] {
  const options = values.map((v) => ({ value: v, label: v }));
  if (current !== '' && !values.includes(current)) options.push({ value: current, label: `${current} (no existe)` });
  return options;
}

/**
 * Proveedor (select de los existentes) + modelo. El modelo se elige entre los que el proveedor declara más los del último listado
 * consultado (combobox filtrable: pueden ser cientos). Si el servicio admite modelos propios (`allowsCustomModel`) también se
 * puede escribir uno; si no, solo se elige de la lista. Elegir un modelo que el proveedor aún no declara lo declara (con los
 * precios del listado), porque el motor exige que el modelo de un perfil esté en `Models`. Un valor guardado que no esté en la
 * lista se conserva y se avisa. Sin ningún modelo conocido, el modelo se escribe a mano.
 */
export function ProviderModelPicker({ model, value, onChange, labels, errors }: ProviderModelPickerProps) {
  const provider = findProvider(model, value.provider);
  const catalog = useCatalogOptional();
  const listings = useProviderListings();
  const def = provider && catalog ? findServiceType(catalog.serviceTypes, effectiveServiceType(provider)) : undefined;
  const allowCustom = def?.allowsCustomModel !== false;
  const canList = def?.listsModels === true && listings.available;
  const listing = provider ? listings.listings[provider.uid] : undefined;
  const declared = useMemo(() => provider?.models.map((m) => m.name).filter((n) => n !== '') ?? [], [provider]);
  const options = useMemo(() => {
    const declaredKeys = new Set(declared.map((n) => n.toLowerCase()));
    const listedOnly = (listing?.models ?? []).filter((m) => !declaredKeys.has(m.name.toLowerCase()));
    return [...declared.map((name) => ({ value: name })), ...listedOnly.map((m) => ({ value: m.name, label: listedOptionLabel(m) }))];
  }, [declared, listing]);
  const known = options.length > 0;
  const outside = known && value.model !== '' && !options.some((o) => o.value === value.model);
  const pick = (name: string) => {
    if (provider && !declared.some((n) => n.toLowerCase() === name.toLowerCase())) {
      const listed = listing?.models.find((m) => m.name === name);
      listings.declareModel(provider.name, listed ? rowFromListing(listed) : { name, extra: {} });
    }
    onChange({ provider: value.provider, model: name });
  };
  const queryError = provider ? (listings.errors[provider.uid] ?? null) : null;
  return (
    <div className="env-grid">
      <Field label={labels.provider} error={errors?.provider}>
        {(c) => (
          <select
            {...c}
            value={value.provider}
            onChange={(e) => {
              const next = findProvider(model, e.target.value);
              const first = next?.models[0]?.name;
              onChange({ provider: e.target.value, model: next && next.models.length > 0 ? first ?? '' : value.model });
            }}
          >
            <option value="">(elige proveedor)</option>
            {providerOptions(
              model.providers.map((p) => p.name),
              value.provider,
            ).map((o) => (
              <option key={o.value} value={o.value}>
                {o.label}
              </option>
            ))}
          </select>
        )}
      </Field>
      <Field
        label={labels.model}
        error={errors?.model ?? queryError}
        hint={
          outside
            ? `«${value.model}» no está en la lista de modelos de «${provider?.name}»: se conserva, pero el motor no lo aceptará al guardar. Elige uno de la lista${allowCustom ? ', escribe otro' : ''} o actualiza los modelos del proveedor.`
            : provider && !known
              ? 'El proveedor no declara modelos: escribe el nombre (sin modelos declarados no hay cálculo de coste).' +
                (canList ? ' O pulsa «Consultar modelos» para elegir de su listado.' : ' En «Proveedores» se pueden consultar con «Actualizar modelos».')
              : known
                ? `${options.length} modelos${listing ? ` (listado ${describeSource(listing.source)})` : ''}: escribe para filtrar, ↑ ↓ para moverte, Intro para elegir${allowCustom ? '; un nombre que no esté también vale' : ''}.`
                : undefined
        }
      >
        {(c) => (
          <div className="env-model-pick">
            {known ? (
              <Combobox {...c} options={options} value={value.model} allowCustom={allowCustom} placeholder="(elige modelo)" onChange={pick} />
            ) : (
              <input {...c} value={value.model} onChange={(e) => onChange({ provider: value.provider, model: e.target.value })} />
            )}
            {provider && canList && (
              <Button
                size="sm"
                variant="ghost"
                busy={listings.busyUid === provider.uid}
                disabled={listings.disabledReason !== null}
                title={listings.disabledReason ?? undefined}
                onClick={() => void listings.query(provider)}
              >
                Consultar modelos
              </Button>
            )}
          </div>
        )}
      </Field>
    </div>
  );
}
