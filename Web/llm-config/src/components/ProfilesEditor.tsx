import { useMemo, useState } from "react";
import { useLabels, useLlmConfigContext } from "../context.tsx";
import { fmt } from "../labels.ts";
import { addProfile, findProvider, removeProfile, renameProfile, updateProfile } from "../model/environmentOps.ts";
import { issueFor, type EnvIssue } from "../model/environmentValidation.ts";
import { allowsFreeOptions, effectiveServiceType, findServiceType, isEmptyValue, readInferencePath, schemaProps, unionProps } from "../model/providerSchema.ts";
import type { EnvModel, InferenceModel, ProfileModel } from "../model/types.ts";
import { FallbackListEditor } from "./FallbackListEditor.tsx";
import { ModelPicker } from "./ModelPicker.tsx";
import type { EnvTabProps } from "./ProvidersEditor.tsx";
import { SchemaInferenceFieldset } from "./SchemaFields.tsx";
import { Button, EntityList, Field } from "./ui.tsx";

/** Id de la entrada «Por defecto» en la lista de perfiles (no es un perfil: no puede chocar con un nombre por el prefijo). */
const PROFILE_DEFAULTS_ID = "__profile-defaults__";

/** Claves que un perfil ya no tiene (son de un agente): si el entorno las trae se conservan tal cual, pero no se editan. */
const AGENT_ONLY_KEYS = ["SystemPrompt", "Skills"];

/** Las claves de `extra` de un perfil que son de un agente, con su grafía. */
const agentOnlyKeys = (profile: ProfileModel): string[] => Object.keys(profile.extra).filter((k) => AGENT_ONLY_KEYS.some((a) => a.toLowerCase() === k.toLowerCase()));

export interface ProfileFormProps {
  model: EnvModel;
  profile: ProfileModel;
  issues: EnvIssue[];
  onChange: (patch: Partial<ProfileModel>) => void;
  onRename: (name: string) => void;
  onDelete: () => void;
}

export function ProfileForm({ model, profile, issues, onChange, onRename, onDelete }: ProfileFormProps) {
  const labels = useLabels();
  const { serviceTypes } = useLlmConfigContext();
  const at = (field: string) => issueFor(issues, profile.uid, field);
  // Los parámetros que se ofrecen son los del esquema del servicio del proveedor del perfil (ámbito `profile`): al cambiar de
  // proveedor cambian los campos y lo que ya estaba escrito y no aplica se conserva sin mostrar.
  const provider = findProvider(model, profile.provider);
  const schema = provider ? findServiceType(serviceTypes, effectiveServiceType(provider))?.schema : undefined;
  // Lo que hereda el perfil en una ruta: «Por defecto (todos los perfiles)» y, si no, el proveedor (proveedor < por defecto < perfil).
  const inherited = (path: string) => {
    const sub = path.slice("Inference.".length);
    const fromDefaults = readInferencePath(model.profileDefaults.inference, sub);
    if (!isEmptyValue(fromDefaults)) return fromDefaults;
    const fromProvider = provider ? readInferencePath(provider.inference, sub) : undefined;
    return isEmptyValue(fromProvider) ? undefined : fromProvider;
  };
  const ignored = agentOnlyKeys(profile);
  return (
    <form className="alc-form" aria-label={fmt(labels.profileAria, profile.name)} onSubmit={(e) => e.preventDefault()}>
      <div className="alc-form__head">
        <h3>{profile.name || labels.unnamed}</h3>
        <Button variant="danger" size="sm" onClick={onDelete}>
          {labels.deleteProfile}
        </Button>
      </div>
      <Field label={labels.name} required error={at("name")} hint={labels.profileNameHint}>
        {(c) => <input {...c} value={profile.name} onChange={(e) => onRename(e.target.value)} />}
      </Field>
      <ModelPicker model={model} value={profile} errors={{ provider: at("provider"), model: at("model") }} onChange={(v) => onChange(v)} />
      {ignored.length > 0 && <p className="alc-note">{fmt(labels.profileAgentKeysKept, ignored.join(", "), profile.name)}</p>}
      <SchemaInferenceFieldset
        scope={fmt(labels.profileScope, profile.name)}
        props={schemaProps(schema, "profile")}
        value={profile.inference}
        onChange={(inference) => onChange({ inference })}
        errorOf={at}
        allowFreeOptions={schema ? allowsFreeOptions(schema) : true}
        unsetLabel={labels.unsetInherit}
        ownerLabel={labels.thisProvider}
        help={labels.profileInferenceHelp}
        inherited={inherited}
      />
      <FallbackListEditor label={fmt(labels.fallbacksOfProfile, profile.name)} model={model} rows={profile.fallbacks} onChange={(fallbacks) => onChange({ fallbacks })} errorOf={(field) => at(`fallbacks.${field}`)} />
    </form>
  );
}

export interface ProfileDefaultsFormProps {
  model: EnvModel;
  issues: EnvIssue[];
  onChange: (inference: InferenceModel) => void;
}

/**
 * `ProfileDefaults.Inference`: la inferencia que heredan todos los perfiles. Los campos son la unión de los parámetros de ámbito
 * `profile` de los servicios que usan los proveedores; un valor solo se aplica a los perfiles cuyo proveedor lo admite.
 */
export function ProfileDefaultsForm({ model, issues, onChange }: ProfileDefaultsFormProps) {
  const labels = useLabels();
  const { serviceTypes } = useLlmConfigContext();
  const schemas = useMemo(() => model.providers.map((p) => findServiceType(serviceTypes, effectiveServiceType(p))?.schema).filter((s) => s !== undefined), [model.providers, serviceTypes]);
  const props = useMemo(() => unionProps(schemas, "profile"), [schemas]);
  return (
    <form className="alc-form" aria-label={labels.defaultsAria} onSubmit={(e) => e.preventDefault()}>
      <div className="alc-form__head">
        <h3>{labels.defaultsEntry}</h3>
      </div>
      <p className="alc-muted">{labels.defaultsHelp}</p>
      <SchemaInferenceFieldset
        scope={labels.defaultsEntry}
        props={props}
        value={model.profileDefaults.inference}
        onChange={onChange}
        errorOf={(field) => issueFor(issues, null, `profileDefaults.${field}`)}
        allowFreeOptions={schemas.length === 0 || schemas.some(allowsFreeOptions)}
        unsetLabel={labels.unsetNone}
        ownerLabel={labels.providersServices}
      />
    </form>
  );
}

/** `DefaultProfile` y `FallbackProviders`: ajustes globales. */
function GlobalSettings({ model, update, issues }: EnvTabProps) {
  const labels = useLabels();
  const known = model.profiles.some((r) => r.name === model.defaultProfile);
  return (
    <section className="alc-global" aria-label={labels.globals}>
      <h3>{labels.globals}</h3>
      <Field label={labels.defaultProfile} error={issueFor(issues, null, "defaultProfile")} hint={labels.defaultProfileHint}>
        {(c) => (
          <select {...c} value={model.defaultProfile} onChange={(e) => update((m) => ({ ...m, defaultProfile: e.target.value }))}>
            <option value="">{labels.noDefaultProfile}</option>
            {model.profiles.map((r) => (
              <option key={r.uid} value={r.name}>
                {r.name}
              </option>
            ))}
            {model.defaultProfile !== "" && !known && <option value={model.defaultProfile}>{fmt(labels.defaultProfileMissing, model.defaultProfile)}</option>}
          </select>
        )}
      </Field>
      <FallbackListEditor
        label={labels.fallbacksGlobal}
        model={model}
        rows={model.fallbackProviders}
        onChange={(fallbackProviders) => update((m) => ({ ...m, fallbackProviders }))}
        errorOf={(field) => issueFor(issues, null, `fallbackProviders.${field}`)}
      />
    </section>
  );
}

export function ProfilesEditor(props: EnvTabProps) {
  const { model, update, issues } = props;
  const labels = useLabels();
  const [selected, setSelected] = useState<string | null>(null);
  const defaultsSelected = selected === PROFILE_DEFAULTS_ID;
  const current = defaultsSelected ? undefined : (model.profiles.find((r) => r.uid === selected) ?? model.profiles[0]);

  const add = () => {
    const next = addProfile(model);
    update(() => next.model);
    setSelected(next.uid);
  };

  return (
    <div className="alc-split">
      <EntityList
        label={labels.profiles}
        items={[
          { id: PROFILE_DEFAULTS_ID, label: labels.defaultsEntry, special: true, invalid: issues.some((i) => i.uid === null && i.field.startsWith("profileDefaults.") && i.severity === "error") },
          ...model.profiles.map((r) => ({ id: r.uid, label: r.name, invalid: issues.some((i) => i.uid === r.uid && i.severity === "error") })),
        ]}
        selectedId={defaultsSelected ? PROFILE_DEFAULTS_ID : (current?.uid ?? null)}
        onSelect={setSelected}
        emptyText={labels.noProfiles}
        unnamed={labels.unnamed}
        invalidText={labels.withErrors}
        footer={
          <Button onClick={add} disabled={model.providers.length === 0} title={model.providers.length === 0 ? labels.addProfileNeedsProvider : undefined}>
            {labels.addProfile}
          </Button>
        }
      />
      <div className="alc-stack">
        <GlobalSettings {...props} />
        {defaultsSelected ? (
          <ProfileDefaultsForm model={model} issues={issues} onChange={(inference) => update((m) => ({ ...m, profileDefaults: { ...m.profileDefaults, inference } }))} />
        ) : current ? (
          <ProfileForm
            key={current.uid}
            model={model}
            profile={current}
            issues={issues}
            onChange={(patch) => update((m) => updateProfile(m, current.uid, patch))}
            onRename={(name) => update((m) => renameProfile(m, current.uid, name))}
            onDelete={() => {
              update((m) => removeProfile(m, current.uid));
              setSelected(null);
            }}
          />
        ) : (
          <p className="alc-muted">{labels.addProfileToStart}</p>
        )}
      </div>
    </div>
  );
}
