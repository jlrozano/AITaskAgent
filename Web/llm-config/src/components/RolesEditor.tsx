import { useMemo, useState } from "react";
import { useLabels, useLlmConfigContext } from "../context.tsx";
import { fmt } from "../labels.ts";
import { addRole, findProvider, removeRole, renameRole, updateRole } from "../model/environmentOps.ts";
import { issueFor, type EnvIssue } from "../model/environmentValidation.ts";
import { allowsFreeOptions, effectiveServiceType, findServiceType, isEmptyValue, readInferencePath, schemaProps, unionProps } from "../model/providerSchema.ts";
import type { EnvModel, InferenceModel, RoleModel } from "../model/types.ts";
import { FallbackListEditor } from "./FallbackListEditor.tsx";
import { ModelPicker } from "./ModelPicker.tsx";
import type { EnvTabProps } from "./ProvidersEditor.tsx";
import { SchemaInferenceFieldset } from "./SchemaFields.tsx";
import { Button, EntityList, Field } from "./ui.tsx";

/** Id de la entrada «Por defecto» en la lista de roles (no es un rol: no puede chocar con un nombre por el prefijo). */
const ROLE_DEFAULTS_ID = "__role-defaults__";

interface RoleFormProps {
  model: EnvModel;
  role: RoleModel;
  issues: EnvIssue[];
  onChange: (patch: Partial<RoleModel>) => void;
  onRename: (name: string) => void;
  onDelete: () => void;
}

export function RoleForm({ model, role, issues, onChange, onRename, onDelete }: RoleFormProps) {
  const labels = useLabels();
  const { serviceTypes, templateNames } = useLlmConfigContext();
  const at = (field: string) => issueFor(issues, role.uid, field);
  // Los parámetros que se ofrecen son los del esquema del servicio del proveedor del rol (ámbito `role`): al cambiar de proveedor
  // cambian los campos y lo que ya estaba escrito y no aplica se conserva sin mostrar.
  const provider = findProvider(model, role.provider);
  const schema = provider ? findServiceType(serviceTypes, effectiveServiceType(provider))?.schema : undefined;
  // Lo que hereda el rol en una ruta: «Por defecto (todos los roles)» y, si no, el proveedor (precedencia proveedor < por defecto < rol).
  const inherited = (path: string) => {
    const sub = path.slice("Inference.".length);
    const fromDefaults = readInferencePath(model.roleDefaults.inference, sub);
    if (!isEmptyValue(fromDefaults)) return fromDefaults;
    const fromProvider = provider ? readInferencePath(provider.inference, sub) : undefined;
    return isEmptyValue(fromProvider) ? undefined : fromProvider;
  };
  return (
    <form className="alc-form" aria-label={fmt(labels.roleAria, role.name)} onSubmit={(e) => e.preventDefault()}>
      <div className="alc-form__head">
        <h3>{role.name || labels.unnamed}</h3>
        <Button variant="danger" size="sm" onClick={onDelete}>
          {labels.deleteRole}
        </Button>
      </div>
      <Field label={labels.name} required error={at("name")} hint={labels.roleNameHint}>
        {(c) => <input {...c} value={role.name} onChange={(e) => onRename(e.target.value)} />}
      </Field>
      <ModelPicker model={model} value={role} errors={{ provider: at("provider"), model: at("model") }} onChange={(v) => onChange(v)} />
      <Field label={labels.systemPrompt} hint={labels.systemPromptHint}>
        {(c) => <textarea {...c} className="alc-mono" rows={4} spellCheck={false} value={role.systemPrompt} onChange={(e) => onChange({ systemPrompt: e.target.value })} />}
      </Field>
      {templateNames.length > 0 && (
        <Field label={labels.useTemplate}>
          {(c) => (
            <select {...c} value="" onChange={(e) => e.target.value !== "" && onChange({ systemPrompt: e.target.value })}>
              <option value="">{labels.chooseTemplate}</option>
              {templateNames.map((n) => (
                <option key={n} value={n}>
                  {n}
                </option>
              ))}
            </select>
          )}
        </Field>
      )}
      <SchemaInferenceFieldset
        scope={`rol ${role.name}`}
        props={schemaProps(schema, "role")}
        value={role.inference}
        onChange={(inference) => onChange({ inference })}
        errorOf={at}
        allowFreeOptions={schema ? allowsFreeOptions(schema) : true}
        unsetLabel={labels.unsetInherit}
        ownerLabel={labels.thisProvider}
        help={labels.roleInferenceHelp}
        inherited={inherited}
      />
      <FallbackListEditor label={fmt(labels.fallbacksOfRole, role.name)} model={model} rows={role.fallbacks} onChange={(fallbacks) => onChange({ fallbacks })} errorOf={(field) => at(`fallbacks.${field}`)} />
    </form>
  );
}

/**
 * `RoleDefaults.Inference`: la inferencia que heredan todos los roles. Los campos son la unión de los parámetros de ámbito `role`
 * de los servicios que usan los proveedores; un valor solo se aplica a los roles cuyo proveedor lo admite.
 */
export function RoleDefaultsForm({ model, issues, onChange }: { model: EnvModel; issues: EnvIssue[]; onChange: (inference: InferenceModel) => void }) {
  const labels = useLabels();
  const { serviceTypes } = useLlmConfigContext();
  const schemas = useMemo(() => model.providers.map((p) => findServiceType(serviceTypes, effectiveServiceType(p))?.schema).filter((s) => s !== undefined), [model.providers, serviceTypes]);
  const props = useMemo(() => unionProps(schemas, "role"), [schemas]);
  return (
    <form className="alc-form" aria-label={labels.defaultsAria} onSubmit={(e) => e.preventDefault()}>
      <div className="alc-form__head">
        <h3>{labels.defaultsEntry}</h3>
      </div>
      <p className="alc-muted">{labels.defaultsHelp}</p>
      <SchemaInferenceFieldset
        scope={labels.defaultsEntry}
        props={props}
        value={model.roleDefaults.inference}
        onChange={onChange}
        errorOf={(field) => issueFor(issues, null, `roleDefaults.${field}`)}
        allowFreeOptions={schemas.length === 0 || schemas.some(allowsFreeOptions)}
        unsetLabel={labels.unsetNone}
        ownerLabel={labels.providersServices}
      />
    </form>
  );
}

/** `DefaultRole` y `FallbackProviders`: ajustes globales. */
function GlobalSettings({ model, update, issues }: EnvTabProps) {
  const labels = useLabels();
  const known = model.roles.some((r) => r.name === model.defaultRole);
  return (
    <section className="alc-global" aria-label={labels.globals}>
      <h3>{labels.globals}</h3>
      <Field label={labels.defaultRole} error={issueFor(issues, null, "defaultRole")} hint={labels.defaultRoleHint}>
        {(c) => (
          <select {...c} value={model.defaultRole} onChange={(e) => update((m) => ({ ...m, defaultRole: e.target.value }))}>
            <option value="">{labels.noDefaultRole}</option>
            {model.roles.map((r) => (
              <option key={r.uid} value={r.name}>
                {r.name}
              </option>
            ))}
            {model.defaultRole !== "" && !known && <option value={model.defaultRole}>{fmt(labels.defaultRoleMissing, model.defaultRole)}</option>}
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

export function RolesEditor(props: EnvTabProps) {
  const { model, update, issues } = props;
  const labels = useLabels();
  const [selected, setSelected] = useState<string | null>(null);
  const defaultsSelected = selected === ROLE_DEFAULTS_ID;
  const current = defaultsSelected ? undefined : (model.roles.find((r) => r.uid === selected) ?? model.roles[0]);

  const add = () => {
    const next = addRole(model);
    update(() => next.model);
    setSelected(next.uid);
  };

  return (
    <div className="alc-split">
      <EntityList
        label={labels.roles}
        items={[
          { id: ROLE_DEFAULTS_ID, label: labels.defaultsEntry, special: true, invalid: issues.some((i) => i.uid === null && i.field.startsWith("roleDefaults.") && i.severity === "error") },
          ...model.roles.map((r) => ({ id: r.uid, label: r.name, invalid: issues.some((i) => i.uid === r.uid && i.severity === "error") })),
        ]}
        selectedId={defaultsSelected ? ROLE_DEFAULTS_ID : (current?.uid ?? null)}
        onSelect={setSelected}
        emptyText={labels.noRoles}
        unnamed={labels.unnamed}
        invalidText={labels.withErrors}
        footer={
          <Button onClick={add} disabled={model.providers.length === 0} title={model.providers.length === 0 ? labels.addRoleNeedsProvider : undefined}>
            {labels.addRole}
          </Button>
        }
      />
      <div className="alc-stack">
        <GlobalSettings {...props} />
        {defaultsSelected ? (
          <RoleDefaultsForm model={model} issues={issues} onChange={(inference) => update((m) => ({ ...m, roleDefaults: { ...m.roleDefaults, inference } }))} />
        ) : current ? (
          <RoleForm
            key={current.uid}
            model={model}
            role={current}
            issues={issues}
            onChange={(patch) => update((m) => updateRole(m, current.uid, patch))}
            onRename={(name) => update((m) => renameRole(m, current.uid, name))}
            onDelete={() => {
              update((m) => removeRole(m, current.uid));
              setSelected(null);
            }}
          />
        ) : (
          <p className="alc-muted">{labels.addRoleToStart}</p>
        )}
      </div>
    </div>
  );
}
