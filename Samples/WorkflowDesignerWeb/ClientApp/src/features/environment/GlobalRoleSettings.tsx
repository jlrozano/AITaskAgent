import { Field } from '../../shared/ui';
import { FallbackListEditor } from './forms/FallbackListEditor';
import { issueFor } from './model/environmentValidation';
import type { EnvTabProps } from './tabProps';

/** `DefaultRole` y `FallbackProviders`: ajustes globales de la sección de proveedores y roles. */
export function GlobalRoleSettings({ model, update, issues }: EnvTabProps) {
  const known = model.roles.some((r) => r.name === model.defaultRole);
  return (
    <section className="env-global" aria-label="Ajustes globales">
      <h3>Globales</h3>
      <Field
        label="DefaultRole"
        error={issueFor(issues, null, 'defaultRole')}
        hint="Rol de los LlmStep sin profileName."
      >
        {(c) => (
          <select {...c} value={model.defaultRole} onChange={(e) => update((m) => ({ ...m, defaultRole: e.target.value }))}>
            <option value="">(sin DefaultRole)</option>
            {model.roles.map((r) => (
              <option key={r.uid} value={r.name}>
                {r.name}
              </option>
            ))}
            {model.defaultRole !== '' && !known && <option value={model.defaultRole}>{model.defaultRole} (no existe)</option>}
          </select>
        )}
      </Field>
      <FallbackListEditor
        label="FallbackProviders (globales)"
        model={model}
        rows={model.fallbackProviders}
        onChange={(fallbackProviders) => update((m) => ({ ...m, fallbackProviders }))}
        errorOf={(field) => issueFor(issues, null, `fallbackProviders.${field}`)}
      />
    </section>
  );
}
