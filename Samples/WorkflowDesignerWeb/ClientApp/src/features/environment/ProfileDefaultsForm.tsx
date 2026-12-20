import { useMemo } from 'react';
import { useCatalogOptional } from '../../state';
import { InferenceEditor } from './forms/InferenceEditor';
import { SchemaInferenceFieldset } from './forms/SchemaInferenceFieldset';
import { effectiveServiceType } from './model/autoModels';
import type { EnvIssue } from './model/environmentValidation';
import { issueFor } from './model/environmentValidation';
import { allowsFreeOptions, findServiceType, unionProps } from './model/providerSchema';
import type { EnvModel, InferenceModel } from './model/types';

/** Id de la entrada «Por defecto» en la lista de perfiles (no es un perfil: no puede chocar con un nombre de perfil por el prefijo). */
export const PROFILE_DEFAULTS_ID = '__profile-defaults__';
export const PROFILE_DEFAULTS_LABEL = 'Por defecto (todos los perfiles)';

export interface ProfileDefaultsFormProps {
  model: EnvModel;
  issues: EnvIssue[];
  onChange: (inference: InferenceModel) => void;
}

/**
 * `ProfileDefaults.Inference`: la inferencia que heredan todos los perfiles. Sin proveedor ni modelo. Los campos son la unión de los
 * parámetros de ámbito `profile` de los servicios que usan los proveedores del paquete; un valor solo se aplica a los perfiles cuyo
 * proveedor lo admite.
 */
export function ProfileDefaultsForm({ model, issues, onChange }: ProfileDefaultsFormProps) {
  const catalog = useCatalogOptional();
  const schemas = useMemo(() => {
    const found = model.providers.map((p) => (catalog ? findServiceType(catalog.serviceTypes, effectiveServiceType(p))?.schema : undefined));
    return found.filter((s) => s !== undefined);
  }, [model.providers, catalog]);
  const props = useMemo(() => unionProps(schemas, 'profile'), [schemas]);
  const at = (field: string) => issueFor(issues, null, `profileDefaults.${field}`);
  return (
    <form className="env-form" aria-label="Valores por defecto de los perfiles" onSubmit={(e) => e.preventDefault()}>
      <div className="env-form__head">
        <h3>{PROFILE_DEFAULTS_LABEL}</h3>
      </div>
      <p className="muted">
        No es un perfil: son valores de inferencia que heredan todos. Un valor solo se aplica a los perfiles cuyo proveedor lo admite, y si un perfil tiene el suyo, gana el del
        perfil. Precedencia: proveedor &lt; por defecto &lt; perfil. Lo que se deja vacío no se guarda.
      </p>
      {schemas.length > 0 ? (
        <SchemaInferenceFieldset
          scope="por defecto"
          props={props}
          value={model.profileDefaults.inference}
          onChange={onChange}
          errorOf={at}
          allowFreeOptions={schemas.some(allowsFreeOptions)}
          unsetLabel="(sin valor)"
          ownerLabel="los servicios de los proveedores de este paquete"
        />
      ) : (
        <InferenceEditor scope="por defecto" value={model.profileDefaults.inference} onChange={onChange} errorOf={(field) => at(`inference.${field}`)} />
      )}
    </form>
  );
}
