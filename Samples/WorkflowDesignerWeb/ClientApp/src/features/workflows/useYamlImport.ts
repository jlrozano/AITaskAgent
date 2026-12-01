// Importar YAML: pegar o subir, leer con la API (from-yaml), mostrar errores con línea y columna y no pisar el
// documento actual sin confirmación.
import { useCallback, useState } from 'react';
import type { ValidationErrorDto, WorkflowDocumentDto } from '../../api/types';
import { errorMessage, useApi, useWorkflow } from '../../state';

/** Los ApiError traen `errors` (422 de from-yaml); se lee sin importar la clase de api/client. */
function errorsOf(error: unknown): ValidationErrorDto[] {
  const list = (error as { errors?: unknown } | null)?.errors;
  return Array.isArray(list) ? (list as ValidationErrorDto[]) : [];
}

export function useYamlImport(onDone: () => void) {
  const api = useApi();
  const { document, dirty, fileName, actions } = useWorkflow();
  const [text, setText] = useState('');
  const [errors, setErrors] = useState<ValidationErrorDto[]>([]);
  const [pending, setPending] = useState<WorkflowDocumentDto | null>(null);
  const [busy, setBusy] = useState(false);

  const apply = useCallback(
    (doc: WorkflowDocumentDto) => {
      actions.load(doc, null, { fileName, dirty: true });
      setPending(null);
      onDone();
    },
    [actions, fileName, onDone],
  );

  const parse = useCallback(async () => {
    setBusy(true);
    try {
      const { document: imported } = await api.fromYaml(text);
      setErrors([]);
      // Un documento vacío y sin cambios se sustituye sin preguntar; en cualquier otro caso, confirmación.
      if (document.steps.length === 0 && !dirty) apply(imported);
      else setPending(imported);
    } catch (e) {
      const list = errorsOf(e);
      setErrors(list.length > 0 ? list : [{ message: errorMessage(e) }]);
    } finally {
      setBusy(false);
    }
  }, [api, text, document.steps.length, dirty, apply]);

  const readFile = useCallback(async (file: File) => {
    setText(await file.text());
    setErrors([]);
  }, []);

  return {
    text,
    setText: (value: string) => {
      setText(value);
      setErrors([]);
    },
    errors,
    pending,
    busy,
    parse,
    readFile,
    confirmReplace: () => pending && apply(pending),
    cancelReplace: () => setPending(null),
  };
}
