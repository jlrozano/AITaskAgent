import { useMemo } from 'react';
import { useCatalogOptional } from '../../state';
import { InferenceEditor } from './forms/InferenceEditor';
import { SchemaInferenceFieldset } from './forms/SchemaInferenceFieldset';
import { effectiveServiceType } from './model/autoModels';
import type { EnvIssue } from './model/environmentValidation';
import { issueFor } from './model/environmentValidation';
import { allowsFreeOptions, findServiceType, unionProps } from './model/providerSchema';
import type { EnvModel, InferenceModel } from './model/types';

/** Id de la entrada «Por defecto» en la lista de roles (no es un rol: no puede chocar con un nombre de rol por el prefijo). */
export const ROLE_DEFAULTS_ID = '__role-defaults__';
export const ROLE_DEFAULTS_LABEL = 'Por defecto (todos los roles)';

export interface RoleDefaultsFormProps {
  model: EnvModel;
  issues: EnvIssue[];
  onChange: (inference: InferenceModel) => void;
}

/**
 * `RoleDefaults.Inference`: la inferencia que heredan todos los roles. Sin proveedor ni modelo. Los campos son la unión de los
 * parámetros de ámbito `role` de los servicios que usan los proveedores del paquete; un valor solo se aplica a los roles cuyo
 * proveedor lo admite.
 */
export function RoleDefaultsForm({ model, issues, onChange }: RoleDefaultsFormProps) {
  const catalog = useCatalogOptional();
  const schemas = useMemo(() => {
    const found = model.providers.map((p) => (catalog ? findServiceType(catalog.serviceTypes, effectiveServiceType(p))?.schema : undefined));
    return found.filter((s) => s !== undefined);
  }, [model.providers, catalog]);
  const props = useMemo(() => unionProps(schemas, 'role'), [schemas]);
  const at = (field: string) => issueFor(issues, null, `roleDefaults.${field}`);
  return (
    <form className="env-form" aria-label="Valores por defecto de los roles" onSubmit={(e) => e.preventDefault()}>
      <div className="env-form__head">
        <h3>{ROLE_DEFAULTS_LABEL}</h3>
      </div>
      <p className="muted">
        No es un rol: son valores de inferencia que heredan todos. Un valor solo se aplica a los roles cuyo proveedor lo admite, y si un rol tiene el suyo, gana el del
        rol. Precedencia: proveedor &lt; por defecto &lt; rol. Lo que se deja vacío no se guarda.
      </p>
      {schemas.length > 0 ? (
        <SchemaInferenceFieldset
          scope="por defecto"
          props={props}
          value={model.roleDefaults.inference}
          onChange={onChange}
          errorOf={at}
          allowFreeOptions={schemas.some(allowsFreeOptions)}
          unsetLabel="(sin valor)"
          ownerLabel="los servicios de los proveedores de este paquete"
        />
      ) : (
        <InferenceEditor scope="por defecto" value={model.roleDefaults.inference} onChange={onChange} errorOf={(field) => at(`inference.${field}`)} />
      )}
    </form>
  );
}
