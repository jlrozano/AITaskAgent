import { Button, Field } from '../../shared/ui';
import { useCatalogOptional } from '../../state';
import { FallbackListEditor } from './forms/FallbackListEditor';
import { InferenceEditor } from './forms/InferenceEditor';
import { ProviderModelPicker } from './forms/ProviderModelPicker';
import { SchemaInferenceFieldset } from './forms/SchemaInferenceFieldset';
import { effectiveServiceType } from './model/autoModels';
import { findProvider } from './model/environmentOps';
import { issueFor, type EnvIssue } from './model/environmentValidation';
import { allowsFreeOptions, findServiceType, schemaProps } from './model/providerSchema';
import type { EnvModel, ProfileModel } from './model/types';

export interface ProfileFormProps {
  model: EnvModel;
  profile: ProfileModel;
  issues: EnvIssue[];
  onChange: (patch: Partial<ProfileModel>) => void;
  onRename: (name: string) => void;
  onDelete: () => void;
}

/** Claves de un perfil que el framework ya no lee (van en un agente). Se conservan en `extra` y solo se avisa. */
const AGENT_ONLY_KEYS = ['SystemPrompt', 'Skills'];

export function ProfileForm({ model, profile, issues, onChange, onRename, onDelete }: ProfileFormProps) {
  const at = (field: string) => issueFor(issues, profile.uid, field);
  const legacy = AGENT_ONLY_KEYS.filter((key) => Object.keys(profile.extra).some((k) => k.toLowerCase() === key.toLowerCase()));
  const catalog = useCatalogOptional();
  // Los parámetros que se ofrecen son los del esquema del servicio del proveedor del perfil (los de ámbito `profile`); al cambiar de
  // proveedor cambian los campos y lo que ya estaba escrito y no aplica se conserva sin mostrar. Sin esquema, los campos de siempre.
  const provider = findProvider(model, profile.provider);
  const schema = provider && catalog ? findServiceType(catalog.serviceTypes, effectiveServiceType(provider))?.schema : undefined;
  return (
    <form className="env-form" aria-label={`Perfil ${profile.name}`} onSubmit={(e) => e.preventDefault()}>
      <div className="env-form__head">
        <h3>{profile.name || '(sin nombre)'}</h3>
        <Button variant="danger" size="sm" onClick={onDelete}>
          Borrar perfil
        </Button>
      </div>
      <Field label="Nombre" required error={at('name')} hint="Es el valor de profileName en los steps LlmStep.">
        {(c) => <input {...c} value={profile.name} onChange={(e) => onRename(e.target.value)} />}
      </Field>
      <ProviderModelPicker
        model={model}
        value={profile}
        labels={{ provider: 'Proveedor', model: 'Modelo' }}
        errors={{ provider: at('provider'), model: at('model') }}
        onChange={(value) => onChange(value)}
      />
      {legacy.length > 0 && (
        <p className="env-warning" role="note">
          Este perfil trae {legacy.join(' y ')} de una configuración antigua. El framework ignora esas claves en un perfil (se conservan al
          guardar): el prompt de sistema y las skills van en un agente (<code>agents/&lt;nombre&gt;.md</code>).
        </p>
      )}
      {schema ? (
        <SchemaInferenceFieldset
          scope={`perfil ${profile.name}`}
          props={schemaProps(schema, 'profile')}
          value={profile.inference}
          onChange={(inference) => onChange({ inference })}
          errorOf={at}
          allowFreeOptions={allowsFreeOptions(schema)}
          unsetLabel="(heredar)"
          ownerLabel="este proveedor"
          help="Vacío = hereda. Precedencia: proveedor < «Por defecto (todos los perfiles)» < perfil: el valor del perfil gana."
        />
      ) : (
        <InferenceEditor
          scope={`perfil ${profile.name}`}
          value={profile.inference}
          onChange={(inference) => onChange({ inference })}
          errorOf={(field) => at(`inference.${field}`)}
        />
      )}
      <FallbackListEditor
        label={`Fallbacks del perfil ${profile.name}`}
        model={model}
        rows={profile.fallbacks}
        onChange={(fallbacks) => onChange({ fallbacks })}
        errorOf={(field) => at(`fallbacks.${field}`)}
      />
    </form>
  );
}
