import { useState } from 'react';
import { Button } from '../../../shared/ui';
import { classifySecret, isReferenceText } from '../model/apiKey';
import { API_KEY_SENTINEL } from '../model/environmentMapping';
import type { SecretRow } from '../model/types';

export interface SecretValueFieldProps {
  /** Nombre accesible del valor («Variables de entorno: valor 1»). */
  label: string;
  value: SecretRow['value'];
  masked: SecretRow['masked'];
  onChange: (patch: Pick<SecretRow, 'value' | 'masked'>) => void;
  invalid?: boolean;
}

const MASK = '••••••••';

/**
 * Valor secreto (variable de entorno o cabecera MCP), con la misma regla que la clave API: `${VARIABLE}` se ve en
 * claro; cualquier otro valor se teclea en un campo de contraseña, el servidor lo cifra y solo se vuelve a ver
 * «Valor guardado» con «Cambiar».
 */
export function SecretValueField({ label, value, masked, onChange, invalid }: SecretValueFieldProps) {
  const [changing, setChanging] = useState(false);
  const kind = classifySecret({ value, masked });

  if (kind === 'saved') {
    return (
      <div className="env-apikey">
        <span className="env-apikey__saved" aria-label={label}>
          Valor guardado <span aria-hidden="true">{MASK}</span>
        </span>
        <Button
          size="sm"
          aria-label={`Cambiar ${label}`}
          onClick={() => {
            setChanging(true);
            onChange({ value: '', masked: false });
          }}
        >
          Cambiar
        </Button>
      </div>
    );
  }
  return (
    <div className="env-apikey">
      <input
        type={isReferenceText(value) ? 'text' : 'password'}
        autoComplete="new-password"
        spellCheck={false}
        aria-label={label}
        aria-invalid={invalid ? true : undefined}
        placeholder="valor o ${VARIABLE}"
        value={value}
        onChange={(e) => onChange({ value: e.target.value, masked: false })}
      />
      {changing && (
        <Button
          size="sm"
          aria-label={`Cancelar el cambio de ${label}`}
          onClick={() => {
            setChanging(false);
            onChange({ value: API_KEY_SENTINEL, masked: true });
          }}
        >
          Cancelar
        </Button>
      )}
    </div>
  );
}
