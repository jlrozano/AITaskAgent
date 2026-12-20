// Proveedor + modelo (de un perfil o de un fallback). El modelo es un desplegable alimentado por lo que declara el proveedor y por su
// último listado consultado; el texto libre solo se ofrece si el servicio lo admite (`allowsCustomModel`).
import { useState } from "react";
import { useLabels, useLlmConfigContext, useProviderListings } from "../context.tsx";
import { fmt, type Labels } from "../labels.ts";
import { findProvider, rowFromListing } from "../model/environmentOps.ts";
import { listedOptionLabel } from "../model/listing.ts";
import { effectiveServiceType, findServiceType } from "../model/providerSchema.ts";
import type { EnvModel } from "../model/types.ts";
import { Button, Field } from "./ui.tsx";

export interface ProviderModelValue {
  provider: string;
  model: string;
}

export interface ModelPickerProps {
  model: EnvModel;
  value: ProviderModelValue;
  onChange: (value: ProviderModelValue) => void;
  errors?: { provider?: string | null; model?: string | null };
}

const CUSTOM = "__alc_custom__";

const sourceText = (labels: Labels, source: "api" | "cache" | "builtin"): string => (source === "api" ? labels.sourceApi : source === "cache" ? labels.sourceCache : labels.sourceBuiltin);

export function ModelPicker({ model, value, onChange, errors }: ModelPickerProps) {
  const labels = useLabels();
  const { serviceTypes } = useLlmConfigContext();
  const listings = useProviderListings();
  const [custom, setCustom] = useState(false);
  const provider = findProvider(model, value.provider);
  const def = provider ? findServiceType(serviceTypes, effectiveServiceType(provider)) : undefined;
  const allowCustom = def ? def.allowsCustomModel : true;
  const canList = !!provider && !!def?.listsModels && listings.available;
  const listing = provider ? listings.listings[provider.uid] : undefined;
  const declared = provider?.models.map((m) => m.name).filter((n) => n !== "") ?? [];
  const listed = listing?.models ?? [];
  const names = [...declared, ...listed.map((m) => m.name).filter((n) => !declared.some((d) => d.toLowerCase() === n.toLowerCase()))];
  const labelOf = (name: string): string => {
    const found = listed.find((m) => m.name === name);
    return found ? listedOptionLabel(found) : name;
  };
  const outside = value.model !== "" && !names.includes(value.model);
  const freeText = allowCustom && (names.length === 0 || custom || outside);
  const queryError = provider ? (listings.errors[provider.uid] ?? null) : null;

  const pick = (name: string) => {
    const detail = listed.find((m) => m.name === name);
    if (provider && detail && provider.models.length > 0 && !declared.some((d) => d.toLowerCase() === name.toLowerCase())) listings.declareModel(provider.name, rowFromListing(detail));
    onChange({ provider: value.provider, model: name });
  };

  const hint = outside
    ? fmt(labels.modelOutside, value.model, provider?.name ?? "")
    : names.length > 0
      ? fmt(labels.modelCount, names.length, listing ? sourceText(labels, listing.source) : labels.modelsDeclared.toLowerCase()) + (allowCustom ? labels.modelCustomAllowed : "")
      : provider
        ? labels.modelNoList
        : undefined;

  return (
    <div className="alc-grid">
      <Field label={labels.provider} required error={errors?.provider}>
        {(c) => (
          <select {...c} value={value.provider} onChange={(e) => onChange({ provider: e.target.value, model: "" })}>
            <option value="">{labels.providerChoose}</option>
            {value.provider !== "" && !provider && <option value={value.provider}>{fmt(labels.notInList, value.provider)}</option>}
            {model.providers.map((p) => (
              <option key={p.uid} value={p.name}>
                {p.name}
              </option>
            ))}
          </select>
        )}
      </Field>
      <Field label={labels.model} required error={errors?.model ?? queryError} hint={hint}>
        {(c) => (
          <div className="alc-modelpick">
            {freeText ? (
              <input {...c} value={value.model} onChange={(e) => onChange({ provider: value.provider, model: e.target.value })} placeholder={labels.modelCustomName} />
            ) : (
              <select
                {...c}
                value={value.model}
                onChange={(e) => {
                  if (e.target.value === CUSTOM) {
                    setCustom(true);
                    return;
                  }
                  pick(e.target.value);
                }}
              >
                <option value="">{labels.modelChoose}</option>
                {names.map((n) => (
                  <option key={n} value={n}>
                    {labelOf(n)}
                  </option>
                ))}
                {allowCustom && <option value={CUSTOM}>{labels.modelOther}</option>}
              </select>
            )}
            {freeText && names.length > 0 && (
              <Button
                size="sm"
                variant="ghost"
                onClick={() => {
                  setCustom(false);
                  if (outside) onChange({ provider: value.provider, model: "" });
                }}
              >
                {labels.modelBackToList}
              </Button>
            )}
            {provider && canList && (
              <Button size="sm" variant="ghost" busy={listings.busyUid === provider.uid} onClick={() => void listings.query(provider)}>
                {labels.queryModels}
              </Button>
            )}
          </div>
        )}
      </Field>
    </div>
  );
}
