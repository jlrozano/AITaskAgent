// Resultado de «Validar» (POST /packages/{id}/validate) compartido: lo muestra el indicador de la cabecera y, para un step C#, el inspector
// (el compilador sitúa cada error en una línea del código del step, §15.4). El resultado caduca con cualquier edición del documento.
// Sin proveedor no hay resultado ni se puede validar (los tests aislados del inspector no lo montan).
import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import { ApiError } from '../api/client';
import type { ValidationErrorDto, ValidationWarningDto } from '../api/types';
import { errorMessage, useApi } from './api';
import { usePackages } from './packages';
import { useSecrets } from './secrets';
import { useWorkflow } from './workflow';

export interface ValidationValue {
  /** Errores del backend para el documento actual; null mientras no se haya validado (o tras editar). */
  remote: ValidationErrorDto[] | null;
  warnings: ValidationWarningDto[];
  /** El backend no pudo validar (red, claves…): el texto del fallo. */
  failure: string | null;
  busy: boolean;
  /** Valida el documento actual en el backend. Nunca rechaza: un fallo queda en `failure`. */
  validate: () => Promise<void>;
}

const EMPTY: ValidationValue = { remote: null, warnings: [], failure: null, busy: false, validate: async () => undefined };
const ValidationContext = createContext<ValidationValue | null>(null);

export function ValidationProvider({ children }: { children: ReactNode }) {
  const api = useApi();
  const { document } = useWorkflow();
  const { current, ensureTrusted } = usePackages();
  const { withUnlock } = useSecrets();
  const [remote, setRemote] = useState<ValidationErrorDto[] | null>(null);
  const [warnings, setWarnings] = useState<ValidationWarningDto[]>([]);
  const [failure, setFailure] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  // El resultado del backend caduca con cualquier edición del documento.
  useEffect(() => {
    setRemote(null);
    setWarnings([]);
    setFailure(null);
  }, [document]);

  const validate = useCallback(async () => {
    if (!current) return;
    setBusy(true);
    try {
      let result;
      try {
        result = await withUnlock(() => api.validate(current.id, document));
      } catch (e) {
        // Validar un workflow con tools exige confiar en el paquete (§8): se pregunta y se reintenta una vez.
        if (!(e instanceof ApiError && e.code === 'untrusted_package' && (await ensureTrusted({ force: true, trust: e.body.trust })))) throw e;
        result = await api.validate(current.id, document);
      }
      setRemote(result.errors);
      setWarnings(result.warnings ?? []);
      setFailure(null);
    } catch (e) {
      setFailure(errorMessage(e));
    } finally {
      setBusy(false);
    }
  }, [api, current, document, ensureTrusted, withUnlock]);

  const value = useMemo<ValidationValue>(() => ({ remote, warnings, failure, busy, validate }), [remote, warnings, failure, busy, validate]);
  return <ValidationContext.Provider value={value}>{children}</ValidationContext.Provider>;
}

export function useValidation(): ValidationValue {
  return useContext(ValidationContext) ?? EMPTY;
}
