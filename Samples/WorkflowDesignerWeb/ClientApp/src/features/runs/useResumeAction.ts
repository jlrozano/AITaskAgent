// Reanudar una ejecución suspendida con el texto de respuesta: valida, llama a useRun().resume y guarda el error.
import { useCallback, useState } from 'react';
import { errorMessage, useRun } from '../../state';
import { parseResponseText } from './suspension';

export function useResumeAction() {
  const { resume } = useRun();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  /** true si la reanudación se aceptó (el backend abre una ejecución nueva). */
  const submit = useCallback(
    async (runId: string, text: string): Promise<boolean> => {
      const parsed = parseResponseText(text);
      if (!parsed.ok) {
        setError(parsed.message);
        return false;
      }
      setBusy(true);
      setError(null);
      try {
        await resume(runId, parsed.value);
        return true;
      } catch (e) {
        setError(errorMessage(e));
        return false;
      } finally {
        setBusy(false);
      }
    },
    [resume],
  );

  return { busy, error, submit, clearError: useCallback(() => setError(null), []) };
}

export type ResumeAction = ReturnType<typeof useResumeAction>;
