import { Field } from '../../shared/ui';
import { FallbackListEditor } from './forms/FallbackListEditor';
import { issueFor } from './model/environmentValidation';
import type { EnvTabProps } from './tabProps';

/** `DefaultProfile` y `FallbackProviders`: ajustes globales de la sección de proveedores y perfiles. */
export function GlobalProfileSettings({ model, update, issues }: EnvTabProps) {
  const known = model.profiles.some((r) => r.name === model.defaultProfile);
  return (
    <section className="env-global" aria-label="Ajustes globales">
      <h3>Globales</h3>
      <Field
        label="DefaultProfile"
        error={issueFor(issues, null, 'defaultProfile')}
        hint="Perfil de los LlmStep sin profileName."
      >
        {(c) => (
          <select {...c} value={model.defaultProfile} onChange={(e) => update((m) => ({ ...m, defaultProfile: e.target.value }))}>
            <option value="">(sin DefaultProfile)</option>
            {model.profiles.map((r) => (
              <option key={r.uid} value={r.name}>
                {r.name}
              </option>
            ))}
            {model.defaultProfile !== '' && !known && <option value={model.defaultProfile}>{model.defaultProfile} (no existe)</option>}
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
