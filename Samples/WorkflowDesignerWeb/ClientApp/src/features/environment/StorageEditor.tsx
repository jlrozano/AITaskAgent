import { Field } from '../../shared/ui';
import { STORE_TYPES, issueFor } from './model/environmentValidation';
import type { StoreModel } from './model/types';
import type { EnvTabProps } from './tabProps';

type StoreKey = 'context' | 'conversation';

interface StoreFieldsProps {
  /** Nombre del almacén: «Contexto» o «Conversación». */
  title: string;
  storeKey: StoreKey;
  store: StoreModel;
  types: readonly string[];
  help: string;
  onChange: (patch: Partial<StoreModel>) => void;
  errorOf: (field: string) => string | null;
}

function StoreFields({ title, storeKey, store, types, help, onChange, errorOf }: StoreFieldsProps) {
  return (
    <fieldset>
      <legend>{title}</legend>
      <p className="ui-field__hint">{help}</p>
      <div className="env-grid">
        <Field label={`Tipo de ${title.toLowerCase()}`} error={errorOf(`storage.${storeKey}.type`)}>
          {(c) => (
            <select {...c} value={store.type} onChange={(e) => onChange({ type: e.target.value })}>
              {!types.includes(store.type) && <option value={store.type}>{`${store.type} (no válido)`}</option>}
              {types.map((t) => (
                <option key={t} value={t}>
                  {t}
                </option>
              ))}
            </select>
          )}
        </Field>
        {store.type !== 'memory' && (
          <Field
            label={`Carpeta de ${title.toLowerCase()}`}
            required
            error={errorOf(`storage.${storeKey}.directory`)}
            hint="Una ruta relativa se resuelve contra el workspace. Admite ${VARIABLE}."
          >
            {(c) => <input {...c} value={store.directory} onChange={(e) => onChange({ directory: e.target.value })} />}
          </Field>
        )}
      </div>
    </fieldset>
  );
}

/** Pestaña «Almacenamiento»: dónde se guardan el contexto de las ejecuciones y las conversaciones. */
export function StorageEditor({ model, update, issues }: EnvTabProps) {
  const set = (key: StoreKey, patch: Partial<StoreModel>) =>
    update((m) => ({ ...m, storage: { ...m.storage, [key]: { ...m.storage[key], ...patch } } }));
  const errorOf = (field: string) => issueFor(issues, null, field);
  return (
    <div className="env-stack">
      <p className="muted">
        Con tipo «memory» no se guarda nada en disco: las ejecuciones suspendidas no sobreviven a un reinicio del servidor (el registro de la
        suspensión se conserva, pero reanudarla da error porque su contexto se perdió). Las carpetas relativas son relativas al workspace.
      </p>
      <StoreFields
        title="Contexto"
        storeKey="context"
        store={model.storage.context}
        types={STORE_TYPES.context}
        help="Guarda el contexto de la ejecución (variables, estado) cuando se suspende, para poder reanudarla."
        onChange={(patch) => set('context', patch)}
        errorOf={errorOf}
      />
      <StoreFields
        title="Conversación"
        storeKey="conversation"
        store={model.storage.conversation}
        types={STORE_TYPES.conversation}
        help="Guarda el historial de mensajes de cada conversationId: «file» en JSON, «yaml» en YAML legible."
        onChange={(patch) => set('conversation', patch)}
        errorOf={errorOf}
      />
    </div>
  );
}
