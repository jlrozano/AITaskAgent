import { CodeEditor } from '../../shared/code';
import { Button, Field } from '../../shared/ui';
import { useCatalogOptional, useTemplateCompletion } from '../../state';
import { FallbackListEditor } from './forms/FallbackListEditor';
import { InferenceEditor } from './forms/InferenceEditor';
import { ProviderModelPicker } from './forms/ProviderModelPicker';
import { SchemaInferenceFieldset } from './forms/SchemaInferenceFieldset';
import { effectiveServiceType } from './model/autoModels';
import { findProvider } from './model/environmentOps';
import { issueFor, type EnvIssue } from './model/environmentValidation';
import { allowsFreeOptions, findServiceType, schemaProps } from './model/providerSchema';
import type { EnvModel, RoleModel } from './model/types';
import type { PluginPromptGroup } from './usePluginPrompts';

export interface RoleFormProps {
  model: EnvModel;
  role: RoleModel;
  issues: EnvIssue[];
  /** Nombres de las plantillas de prompt disponibles. */
  promptNames: string[];
  /** Prompts que traen los plugins (solo lectura): se pueden usar por su nombre como los del paquete. */
  pluginPrompts?: PluginPromptGroup[];
  onChange: (patch: Partial<RoleModel>) => void;
  onRename: (name: string) => void;
  onDelete: () => void;
}

export function RoleForm({ model, role, issues, promptNames, pluginPrompts = [], onChange, onRename, onDelete }: RoleFormProps) {
  const at = (field: string) => issueFor(issues, role.uid, field);
  const templates = useTemplateCompletion();
  const catalog = useCatalogOptional();
  // Los parámetros que se ofrecen son los del esquema del servicio del proveedor del rol (los de ámbito `role`); al cambiar de
  // proveedor cambian los campos y lo que ya estaba escrito y no aplica se conserva sin mostrar. Sin esquema, los campos de siempre.
  const provider = findProvider(model, role.provider);
  const schema = provider && catalog ? findServiceType(catalog.serviceTypes, effectiveServiceType(provider))?.schema : undefined;
  return (
    <form className="env-form" aria-label={`Rol ${role.name}`} onSubmit={(e) => e.preventDefault()}>
      <div className="env-form__head">
        <h3>{role.name || '(sin nombre)'}</h3>
        <Button variant="danger" size="sm" onClick={onDelete}>
          Borrar rol
        </Button>
      </div>
      <Field label="Nombre" required error={at('name')} hint="Es el valor de profileName en los steps LlmStep.">
        {(c) => <input {...c} value={role.name} onChange={(e) => onRename(e.target.value)} />}
      </Field>
      <ProviderModelPicker
        model={model}
        value={role}
        labels={{ provider: 'Proveedor', model: 'Modelo' }}
        errors={{ provider: at('provider'), model: at('model') }}
        onChange={(value) => onChange(value)}
      />
      <Field label="SystemPrompt" hint="Nombre de una plantilla (pestaña Prompts) o el texto directamente.">
        {(c) => <CodeEditor {...c} language="text" rows={4} value={role.systemPrompt} completions={[templates]} onChange={(systemPrompt) => onChange({ systemPrompt })} />}
      </Field>
      {(promptNames.length > 0 || pluginPrompts.length > 0) && (
        <Field label="Usar plantilla como SystemPrompt">
          {(c) => (
            <select {...c} value="" onChange={(e) => e.target.value !== '' && onChange({ systemPrompt: e.target.value })}>
              <option value="">(elige plantilla)</option>
              {promptNames.map((name) => (
                <option key={name} value={name}>
                  {name}
                </option>
              ))}
              {pluginPrompts.map((group) => (
                <optgroup key={group.id} label={`Plugin ${group.id}`}>
                  {group.names.map((name) => (
                    <option key={`${group.id}/${name}`} value={name}>
                      {name}
                    </option>
                  ))}
                </optgroup>
              ))}
            </select>
          )}
        </Field>
      )}
      {schema ? (
        <SchemaInferenceFieldset
          scope={`rol ${role.name}`}
          props={schemaProps(schema, 'role')}
          value={role.inference}
          onChange={(inference) => onChange({ inference })}
          errorOf={at}
          allowFreeOptions={allowsFreeOptions(schema)}
          unsetLabel="(heredar)"
          ownerLabel="este proveedor"
          help="Vacío = hereda. Precedencia: proveedor < «Por defecto (todos los roles)» < rol: el valor del rol gana."
        />
      ) : (
        <InferenceEditor
          scope={`rol ${role.name}`}
          value={role.inference}
          onChange={(inference) => onChange({ inference })}
          errorOf={(field) => at(`inference.${field}`)}
        />
      )}
      <FallbackListEditor
        label={`Fallbacks del rol ${role.name}`}
        model={model}
        rows={role.fallbacks}
        onChange={(fallbacks) => onChange({ fallbacks })}
        errorOf={(field) => at(`fallbacks.${field}`)}
      />
    </form>
  );
}
