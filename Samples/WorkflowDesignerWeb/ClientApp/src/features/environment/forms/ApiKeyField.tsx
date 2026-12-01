import { useState } from 'react';
import { Button, Field } from '../../../shared/ui';
import { classifyApiKey, isReferenceText, normalizeApiKey, variableNameOf } from '../model/apiKey';
import { API_KEY_SENTINEL } from '../model/environmentMapping';
import type { ProviderModel } from '../model/types';

export interface ApiKeyFieldProps {
  provider: Pick<ProviderModel, 'apiKey' | 'apiKeyMasked'>;
  onChange: (patch: Pick<ProviderModel, 'apiKey' | 'apiKeyMasked'>) => void;
  /** El servicio exige clave (su esquema la marca obligatoria). */
  required?: boolean;
  error?: string | null;
}

const MASK = '••••••••';

/**
 * Clave API. Una referencia `${VARIABLE}` se ve en claro; cualquier otro valor es un secreto: se teclea en un campo
 * de contraseña (sin botón de mostrar), el servidor lo cifra y la interfaz solo vuelve a mostrar «Clave guardada».
 */
export function ApiKeyField({ provider, onChange, required, error }: ApiKeyFieldProps) {
  const [changing, setChanging] = useState(false);
  const kind = classifyApiKey(provider);

  if (kind === 'saved') {
    return (
      <Field label="Clave API" required={required} error={error} hint="Guardada cifrada en el servidor; no se puede ver. «Cambiar» para sustituirla.">
        {(control) => (
          <div className="env-apikey">
            <span id={control.id} className="env-apikey__saved">
              Clave guardada <span aria-hidden="true">{MASK}</span>
            </span>
            <Button
              size="sm"
              aria-label="Cambiar clave API"
              onClick={() => {
                setChanging(true);
                onChange({ apiKey: '', apiKeyMasked: false });
              }}
            >
              Cambiar
            </Button>
          </div>
        )}
      </Field>
    );
  }

  const reference = kind === 'reference';
  const hint = reference
    ? `Referencia a la variable de entorno «${variableNameOf(normalizeApiKey(provider.apiKey))}»; el motor la sustituye al arrancar.`
    : 'Pega la clave: se guarda cifrada y no se vuelve a mostrar. O escribe una referencia ${VARIABLE}.';
  return (
    <Field label="Clave API" required={required} error={error} hint={hint}>
      {(control) => (
        <div className="env-apikey">
          <input
            {...control}
            type={isReferenceText(provider.apiKey) ? 'text' : 'password'}
            autoComplete="new-password"
            spellCheck={false}
            value={provider.apiKey}
            onChange={(e) => onChange({ apiKey: e.target.value, apiKeyMasked: false })}
          />
          {changing && (
            <Button
              size="sm"
              onClick={() => {
                setChanging(false);
                onChange({ apiKey: API_KEY_SENTINEL, apiKeyMasked: true });
              }}
            >
              Cancelar
            </Button>
          )}
        </div>
      )}
    </Field>
  );
}
