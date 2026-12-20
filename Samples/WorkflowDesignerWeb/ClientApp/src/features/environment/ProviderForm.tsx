import type { ServiceTypeDto } from '../../api/types';
import { Button, Field } from '../../shared/ui';
import { ApiKeyField } from './forms/ApiKeyField';
import { InferenceEditor } from './forms/InferenceEditor';
import { ModelListEditor } from './forms/ModelListEditor';
import { SchemaFields } from './forms/SchemaFields';
import { SchemaInferenceFieldset } from './forms/SchemaInferenceFieldset';
import { effectiveServiceType } from './model/autoModels';
import { isKnownServiceType, issueFor, type EnvIssue } from './model/environmentValidation';
import { allowsFreeOptions, findServiceType, hiddenPaths, providerPaths, readProviderPath, requiredIssueField, schemaProps, writeProviderPath, type SchemaProp } from './model/providerSchema';
import type { ProviderModel } from './model/types';
import type { ModelRefreshState } from './useModelRefresh';
import { useProviderListings } from './useProviderListings';

export interface ProviderFormProps {
  provider: ProviderModel;
  issues: EnvIssue[];
  /** `ServiceType` que el motor registra (de `GET /api/catalog`). Vacío: el servidor no los da y el campo es de texto libre. */
  serviceTypes: ServiceTypeDto[];
  onChange: (patch: Partial<ProviderModel>) => void;
  /** Renombra arrastrando las referencias de perfiles y fallbacks. */
  onRename: (name: string) => void;
  onDelete: () => void;
  /** «Actualizar modelos»; ausente si la fuente de la configuración no es un paquete (biblioteca). */
  models?: {
    state: ModelRefreshState | null;
    /** Por qué no se puede consultar ahora (cambios sin guardar...); null si se puede. */
    disabledReason: string | null;
    onRefresh: () => void;
  };
}

const UNSET = '';

export function ProviderForm({ provider, issues, serviceTypes, onChange, onRename, onDelete, models }: ProviderFormProps) {
  const at = (field: string) => issueFor(issues, provider.uid, field);
  const names = serviceTypes.map((t) => t.name);
  const unknown = names.length > 0 && provider.serviceType !== '' && !names.some((n) => n.toLowerCase() === provider.serviceType.trim().toLowerCase());
  const listsModels = serviceTypes.some((t) => t.listsModels && isKnownServiceType(effectiveServiceType(provider), [t.name]));
  const refreshState = models?.state?.uid === provider.uid ? models.state : null;
  const listings = useProviderListings();
  const listing = listings.listings[provider.uid];
  // Lo que se muestra sale del esquema del servicio; sin esquema (servidor antiguo, servicio desconocido) valen los campos de siempre.
  const def = findServiceType(serviceTypes, effectiveServiceType(provider));
  const schema = def?.schema;
  const scoped = schemaProps(schema, 'provider');
  const connection = scoped.filter((p) => p.section === 'connection' && p.path !== 'ApiKey');
  const apiKeyProp = scoped.find((p) => p.path === 'ApiKey');
  const inferenceProps = scoped.filter((p) => p.section !== 'connection');
  const hiddenConnection = hiddenPaths(providerPaths(provider).filter((p) => !p.startsWith('Inference.')), scoped, false);
  const errorOfProp = (prop: SchemaProp) => at(requiredIssueField(prop));
  const allowCustom = def?.allowsCustomModel !== false;
  return (
    <form className="env-form" aria-label={`Proveedor ${provider.name}`} onSubmit={(e) => e.preventDefault()}>
      <div className="env-form__head">
        <h3>{provider.name || '(sin nombre)'}</h3>
        <Button variant="danger" size="sm" onClick={onDelete}>
          Borrar proveedor
        </Button>
      </div>
      <div className="env-grid">
        <Field label="Nombre" required error={at('name')} hint="Los perfiles lo referencian por este nombre; al renombrar se actualizan.">
          {(c) => <input {...c} value={provider.name} onChange={(e) => onRename(e.target.value)} />}
        </Field>
        <Field
          label="ServiceType"
          hint={
            unknown
              ? `«${provider.serviceType}» no es un servicio registrado en este motor (${names.join(', ')}). Se conserva tal cual, pero las ejecuciones fallarán hasta que elijas uno válido.`
              : 'Servicio registrado en el motor. Vacío = el nombre del proveedor.'
          }
        >
          {(c) =>
            names.length > 0 ? (
              <select {...c} value={provider.serviceType} onChange={(e) => onChange({ serviceType: e.target.value })}>
                <option value={UNSET}>(el nombre del proveedor)</option>
                {unknown && <option value={provider.serviceType}>{`${provider.serviceType} (desconocido)`}</option>}
                {names.map((n) => (
                  <option key={n} value={n}>
                    {n}
                  </option>
                ))}
              </select>
            ) : (
              <input {...c} value={provider.serviceType} onChange={(e) => onChange({ serviceType: e.target.value })} />
            )
          }
        </Field>
        {schema ? (
          <SchemaFields
            props={connection}
            read={(path) => readProviderPath(provider, path)}
            write={(path, v) => onChange(writeProviderPath(provider, path, v))}
            errorOf={errorOfProp}
          />
        ) : (
          <>
            <Field label="BaseUrl" required error={at('baseUrl')}>
              {(c) => <input {...c} value={provider.baseUrl} onChange={(e) => onChange({ baseUrl: e.target.value })} />}
            </Field>
            <Field label="ApiVersion">
              {(c) => <input {...c} value={provider.apiVersion} onChange={(e) => onChange({ apiVersion: e.target.value })} />}
            </Field>
          </>
        )}
      </div>
      {(!schema || apiKeyProp) && <ApiKeyField key={provider.uid} provider={provider} onChange={onChange} required={apiKeyProp?.required} error={apiKeyProp ? at(requiredIssueField(apiKeyProp)) : null} />}
      {schema && hiddenConnection.length > 0 && (
        <p className="muted env-inference__hidden">
          Se conservan sin mostrar, porque no aplican a este servicio: {hiddenConnection.join(', ')}.
        </p>
      )}
      {schema ? (
        <SchemaInferenceFieldset
          scope={`proveedor ${provider.name}`}
          props={inferenceProps}
          value={provider.inference}
          onChange={(inference) => onChange({ inference })}
          errorOf={at}
          allowFreeOptions={allowsFreeOptions(schema)}
          ownerLabel="este servicio"
          help="Valores del proveedor: los perfiles los heredan salvo que «Por defecto (todos los perfiles)» o el propio perfil den otro. Precedencia: proveedor < por defecto < perfil."
        />
      ) : (
        <InferenceEditor
          scope={`proveedor ${provider.name}`}
          value={provider.inference}
          onChange={(inference) => onChange({ inference })}
          errorOf={(field) => at(`inference.${field}`)}
        />
      )}
      {models && (
        <div className="env-refresh">
          <Button
            onClick={models.onRefresh}
            busy={refreshState?.busy}
            disabled={!listsModels || models.disabledReason !== null}
            title={!listsModels ? 'Este servicio no permite listar sus modelos: se añaden a mano.' : (models.disabledReason ?? undefined)}
          >
            Actualizar modelos
          </Button>
          <span className="muted env-refresh__hint">
            {!listsModels
              ? 'Este servicio no permite listar sus modelos: se añaden a mano.'
              : (models.disabledReason ?? 'Pregunta al proveedor con la clave guardada y rellena la lista de modelos (no borra los que ya hay).')}
          </span>
          {refreshState?.message && (
            <p className={refreshState.tone === 'error' ? 'ui-field__error' : 'env-refresh__result'} role={refreshState.tone === 'error' ? 'alert' : 'status'}>
              {refreshState.message}
            </p>
          )}
        </div>
      )}
      <ModelListEditor
        models={provider.models}
        onChange={(next) => onChange({ models: next })}
        errorOf={(field) => at(`models.${field}`)}
        allowBlank={allowCustom || !listsModels}
        picker={
          listsModels || listing
            ? {
                models: listing?.models ?? [],
                source: listing?.source,
                busy: listings.busyUid === provider.uid,
                onQuery: listings.available ? () => void listings.query(provider) : undefined,
                disabledReason: listings.disabledReason,
                error: listings.errors[provider.uid] ?? null,
              }
            : undefined
        }
      />
    </form>
  );
}
