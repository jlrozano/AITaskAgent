// Borrador editable de proveedores y perfiles. Parte de `environment` (lo que devolvió el backend), detecta cambios
// por huella de contenido y se resincroniza cuando el entorno cambia y no hay nada sin guardar.
import { useCallback, useEffect, useState } from 'react';
import type { EnvironmentDto } from '../../api/types';
import { fingerprint, fromWire } from './model/environmentMapping';
import type { EnvModel } from './model/types';

export interface EnvironmentDraft {
  draft: EnvModel;
  dirty: boolean;
  update: (change: (model: EnvModel) => EnvModel) => void;
  /** Da por guardado `saved` (lo que se envió) hasta que `environment` se refresque. */
  commit: (saved: EnvModel) => void;
  discard: () => void;
}

export function useEnvironmentDraft(environment: EnvironmentDto): EnvironmentDraft {
  const [draft, setDraft] = useState<EnvModel>(() => fromWire(environment));
  const [base, setBase] = useState<string>(() => fingerprint(draft));
  const dirty = fingerprint(draft) !== base;

  useEffect(() => {
    if (dirty) return;
    const next = fromWire(environment);
    const nextPrint = fingerprint(next);
    if (nextPrint !== base) {
      setDraft(next);
      setBase(nextPrint);
    }
  }, [environment, dirty, base]);

  const update = useCallback((change: (model: EnvModel) => EnvModel) => setDraft((current) => change(current)), []);
  const commit = useCallback((saved: EnvModel) => {
    setDraft(saved);
    setBase(fingerprint(saved));
  }, []);
  const discard = useCallback(() => {
    const next = fromWire(environment);
    setDraft(next);
    setBase(fingerprint(next));
  }, [environment]);

  return { draft, dirty, update, commit, discard };
}
