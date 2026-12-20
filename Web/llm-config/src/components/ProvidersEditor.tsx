import { useRef, useState } from "react";
import { useLabels, useLlmConfigContext, useProviderListings } from "../context.tsx";
import { fmt, type Labels } from "../labels.ts";
import { addProvider, mergeProviderModels, providerUsage, removeProvider, renameProvider, updateProvider } from "../model/environmentOps.ts";
import { issueFor, type EnvIssue } from "../model/environmentValidation.ts";
import type { SourceKind } from "../model/listing.ts";
import { allowsFreeOptions, effectiveServiceType, findServiceType, hiddenPaths, providerPaths, propIssueField, readProviderPath, schemaProps, serviceTypeDescription, serviceTypeTitle, writeProviderPath, type SchemaProp } from "../model/providerSchema.ts";
import type { EnvModel, ProviderModel } from "../model/types.ts";
import { ModelListEditor } from "./forms.tsx";
import { SchemaFields, SchemaInferenceFieldset } from "./SchemaFields.tsx";
import { Button, EntityList, Field } from "./ui.tsx";

export interface EnvTabProps {
  model: EnvModel;
  update: (change: (model: EnvModel) => EnvModel) => void;
  issues: EnvIssue[];
}

/** Sin esquema (servicio desconocido) valen los campos de conexión habituales. */
const generic = (key: string, secret = false): SchemaProp => ({ key, path: key, section: "connection", kind: "string", secret, required: false, scopes: ["provider", "profile", "step"] });
const FALLBACK_CONNECTION: SchemaProp[] = [generic("BaseUrl"), generic("ApiVersion"), generic("ApiKey", true)];

const sourceText = (labels: Labels, source: SourceKind): string => (source === "api" ? labels.sourceApi : source === "cache" ? labels.sourceCache : labels.sourceBuiltin);

interface RefreshState {
  uid: string;
  busy: boolean;
  message: string | null;
}

export interface ProviderFormProps {
  provider: ProviderModel;
  issues: EnvIssue[];
  onChange: (patch: Partial<ProviderModel>) => void;
  onRename: (name: string) => void;
  onDelete: () => void;
  onRefreshModels: () => void;
  refresh: RefreshState | null;
}

/** Formulario de un proveedor: solo los campos que publica el esquema de su tipo de servicio, en su sección. */
export function ProviderForm({ provider, issues, onChange, onRename, onDelete, onRefreshModels, refresh }: ProviderFormProps) {
  const labels = useLabels();
  const { serviceTypes } = useLlmConfigContext();
  const listings = useProviderListings();
  const at = (field: string) => issueFor(issues, provider.uid, field);
  const names = serviceTypes.map((t) => t.name);
  const unknown = names.length > 0 && provider.serviceType !== "" && !names.some((n) => n.toLowerCase() === provider.serviceType.trim().toLowerCase());
  const def = findServiceType(serviceTypes, effectiveServiceType(provider));
  const schema = def?.schema;
  const scoped = schemaProps(schema, "provider");
  const connection = def ? scoped.filter((p) => p.section === "connection") : FALLBACK_CONNECTION;
  const inferenceProps = scoped.filter((p) => p.section !== "connection");
  const hiddenConnection = def ? hiddenPaths(providerPaths(provider).filter((p) => !p.startsWith("Inference.")), scoped, false) : [];
  const listsModels = !!def?.listsModels;
  const described = serviceTypeDescription(def);
  const optionText = (t: (typeof serviceTypes)[number]) => {
    const title = serviceTypeTitle(t);
    return title && title.toLowerCase() !== t.name.toLowerCase() ? fmt(labels.serviceTypeOption, t.name, title) : t.name;
  };
  const state = refresh?.uid === provider.uid ? refresh : null;
  const listingError = listings.errors[provider.uid] ?? null;
  return (
    <form className="alc-form" aria-label={fmt(labels.providerAria, provider.name)} onSubmit={(e) => e.preventDefault()}>
      <div className="alc-form__head">
        <h3>{provider.name || labels.unnamed}</h3>
        <Button variant="danger" size="sm" onClick={onDelete}>
          {labels.deleteProvider}
        </Button>
      </div>
      <div className="alc-grid">
        <Field label={labels.name} required error={at("name")} hint={labels.providerNameHint}>
          {(c) => <input {...c} value={provider.name} onChange={(e) => onRename(e.target.value)} />}
        </Field>
        <Field
          label={labels.serviceType}
          error={at("serviceType")}
          hint={unknown && !at("serviceType") ? fmt(labels.serviceTypeUnknownHint, provider.serviceType, names.join(", ")) : !def && names.length > 0 ? labels.serviceTypeNoSchema : (described ?? labels.serviceTypeHint)}
        >
          {(c) =>
            names.length > 0 ? (
              <select {...c} value={provider.serviceType} title={described} onChange={(e) => onChange({ serviceType: e.target.value })}>
                <option value="">{labels.serviceTypeDefault}</option>
                {unknown && <option value={provider.serviceType}>{fmt(labels.serviceTypeUnknownOption, provider.serviceType)}</option>}
                {serviceTypes.map((t) => (
                  <option key={t.name} value={t.name} title={serviceTypeDescription(t)}>
                    {optionText(t)}
                  </option>
                ))}
              </select>
            ) : (
              <input {...c} value={provider.serviceType} onChange={(e) => onChange({ serviceType: e.target.value })} />
            )
          }
        </Field>
        <SchemaFields props={connection} read={(path) => readProviderPath(provider, path)} write={(path, v) => onChange(writeProviderPath(provider, path, v))} errorOf={(prop) => at(propIssueField(prop))} />
      </div>
      {hiddenConnection.length > 0 && <p className="alc-muted">{fmt(labels.hiddenKept, labels.thisService, hiddenConnection.join(", "))}</p>}
      <SchemaInferenceFieldset
        scope={`${labels.provider.toLowerCase()} ${provider.name}`}
        props={inferenceProps}
        value={provider.inference}
        onChange={(inference) => onChange({ inference })}
        errorOf={at}
        allowFreeOptions={schema ? allowsFreeOptions(schema) : true}
        ownerLabel={labels.thisService}
        help={labels.providerInferenceHelp}
      />
      <div className="alc-refresh">
        <Button onClick={onRefreshModels} busy={state?.busy || listings.busyUid === provider.uid} disabled={!listsModels || !listings.available}>
          {labels.refreshModels}
        </Button>
        <span className="alc-muted">{listsModels ? labels.refreshModelsHint : labels.noListModels}</span>
        {state?.message && (
          <p className="alc-note" role="status">
            {state.message}
          </p>
        )}
        {listingError && (
          <p className="alc-error" role="alert">
            {listingError}
          </p>
        )}
      </div>
      <ModelListEditor models={provider.models} onChange={(models) => onChange({ models })} errorOf={(field) => at(`models.${field}`)} />
    </form>
  );
}

export function ProvidersEditor({ model, update, issues }: EnvTabProps) {
  const labels = useLabels();
  const { serviceTypes } = useLlmConfigContext();
  const listings = useProviderListings();
  const [selected, setSelected] = useState<string | null>(null);
  const [blocked, setBlocked] = useState<{ name: string; profiles: string[]; global: boolean } | null>(null);
  const [refresh, setRefresh] = useState<RefreshState | null>(null);
  const latest = useRef(model);
  latest.current = model;
  const current = model.providers.find((p) => p.uid === selected) ?? model.providers[0];

  const add = () => {
    const next = addProvider(model, serviceTypes[0]?.name ?? "");
    update(() => next.model);
    setSelected(next.uid);
  };

  const remove = () => {
    if (!current) return;
    const result = removeProvider(model, current.uid);
    if (result) {
      update(() => result);
      setSelected(null);
    } else {
      const usage = providerUsage(model, current.name);
      setBlocked({ name: current.name, profiles: usage.profiles, global: usage.inGlobalFallbacks });
    }
  };

  /** «Actualizar modelos»: consulta con los datos del formulario y fusiona el resultado sin perder nada de lo que ya hay. */
  const refreshModels = async (provider: ProviderModel) => {
    setRefresh({ uid: provider.uid, busy: true, message: null });
    const listing = await listings.query(provider);
    if (!listing) {
      setRefresh({ uid: provider.uid, busy: false, message: null });
      return;
    }
    const names = listing.models.map((m) => m.name);
    const merged = mergeProviderModels(latest.current, provider.uid, names, listing.models);
    update((m) => mergeProviderModels(m, provider.uid, names, listing.models).model);
    const kept = merged.keptOutside.length > 0 ? fmt(labels.modelsKept, merged.keptOutside.length, merged.keptOutside.slice(0, 3).join(", ") + (merged.keptOutside.length > 3 ? "…" : "")) : "";
    setRefresh({ uid: provider.uid, busy: false, message: fmt(labels.modelsLoaded, merged.total, sourceText(labels, listing.source), merged.added, kept) });
  };

  return (
    <div className="alc-split">
      <EntityList
        label={labels.providers}
        items={model.providers.map((p) => ({ id: p.uid, label: p.name, invalid: issues.some((i) => i.uid === p.uid && i.severity === "error") }))}
        selectedId={current?.uid ?? null}
        onSelect={setSelected}
        emptyText={labels.noProviders}
        unnamed={labels.unnamed}
        invalidText={labels.withErrors}
        footer={<Button onClick={add}>{labels.addProvider}</Button>}
      />
      {current ? (
        <ProviderForm
          key={current.uid}
          provider={current}
          issues={issues}
          refresh={refresh}
          onRefreshModels={() => void refreshModels(current)}
          onChange={(patch) => update((m) => updateProvider(m, current.uid, patch))}
          onRename={(name) => update((m) => renameProvider(m, current.uid, name))}
          onDelete={remove}
        />
      ) : (
        <p className="alc-muted">{labels.addProviderToStart}</p>
      )}
      {blocked && (
        <div className="alc-dialog" role="alertdialog" aria-label={labels.providerInUseTitle}>
          <h4>{labels.providerInUseTitle}</h4>
          <p>{fmt(labels.providerInUseBody, blocked.name)}</p>
          <ul>
            {blocked.profiles.map((profile) => (
              <li key={profile}>{fmt(labels.profileItem, profile)}</li>
            ))}
            {blocked.global && <li>{labels.globalFallbacksItem}</li>}
          </ul>
          <Button onClick={() => setBlocked(null)}>{labels.understood}</Button>
        </div>
      )}
    </div>
  );
}
