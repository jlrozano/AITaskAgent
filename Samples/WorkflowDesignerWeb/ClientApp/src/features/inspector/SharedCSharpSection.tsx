// «C# del paquete» (§15): `csharp/shared.cs`, las declaraciones que comparten todos los CSharpStep del paquete (clases, utilidades, hooks con
// [Hook], [Validator] y [ResultValidator], tipos de respuesta con [ResponseType]). Se guarda en el paquete al pulsar «Guardar C#» (como un
// schema o un prompt: el servidor actualiza el zip con esa entrada); los hooks que declara aparecen en el selector de «Hooks».
import { useCallback, useEffect, useState } from 'react';
import { Button } from '../../shared/ui';
import { useToast } from '../../shared/ui';
import { CodeEditor } from '../../shared/code';
import { errorMessage, useApi, useCSharpCompletion, useHooks, usePackages, useValidation } from '../../state';

export function SharedCSharpSection() {
  const api = useApi();
  const { current, persisted, refreshTrust } = usePackages();
  const { diagnostics, refresh } = useHooks();
  const { remote } = useValidation();
  const { show } = useToast();
  const completion = useCSharpCompletion(null);
  const packageId = current?.id ?? null;
  const readOnly = current?.readOnly ?? false;
  const [saved, setSaved] = useState<string | null>(null);
  const [text, setText] = useState('');
  const [loading, setLoading] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    if (!packageId) return;
    let alive = true;
    setLoading(true);
    api
      .getSharedCSharp(packageId)
      .then((body) => alive && (setSaved(body.text), setText(body.text ?? ''), setError(null)))
      .catch((e: unknown) => alive && setError(errorMessage(e)))
      .finally(() => alive && setLoading(false));
    return () => {
      alive = false;
    };
  }, [api, packageId, current?.editId]);

  const dirty = text !== (saved ?? '');

  const save = useCallback(async () => {
    if (!packageId) return;
    setBusy(true);
    try {
      await persisted(() => api.saveSharedCSharp(packageId, text));
      setSaved(text === '' ? null : text);
      refresh();
      void refreshTrust();
      show(text === '' ? 'C# compartido eliminado del paquete.' : 'C# compartido guardado en el paquete.', 'success');
    } catch (e) {
      show(errorMessage(e), 'error');
    } finally {
      setBusy(false);
    }
  }, [api, packageId, persisted, refresh, refreshTrust, show, text]);

  if (!packageId) return null;
  const shared = [...diagnostics, ...(remote ?? [])].filter((d, i, all) => d.file === 'csharp/shared.cs' && all.findIndex((o) => o.message === d.message && o.line === d.line) === i);
  return (
    <section aria-label="C# del paquete">
      <h4 className="inspector-subtitle">C# del paquete</h4>
      <p className="inspector-note">
        Declaraciones comunes de los steps CSharpStep (fichero <code>csharp/shared.cs</code>): clases y utilidades, y los hooks con <code>[Hook]</code>,{' '}
        <code>[Validator]</code> y <code>[ResultValidator]</code>. El código se ejecuta en el proceso del backend con sus permisos.
      </p>
      {error && (
        <p className="inspector-warning" role="alert">
          {error}
        </p>
      )}
      <CodeEditor
        aria-label="C# compartido (csharp/shared.cs)"
        language="csharp"
        rows={12}
        value={text}
        disabled={loading || readOnly}
        placeholder="public static class Utilidades { ... }"
        onChange={setText}
        completions={[completion]}
        diagnostics={shared.filter((d) => d.line !== undefined).map((d) => ({ line: d.line!, column: d.column, severity: 'error' as const, message: d.message }))}
      />
      <div className="inspector-actions">
        <Button variant="primary" onClick={() => void save()} busy={busy} disabled={!dirty || readOnly || loading}>
          Guardar C#
        </Button>
        {dirty && <span className="muted"> Cambios sin guardar.</span>}
      </div>
      {shared.length > 0 && (
        <ul className="inspector-errors csharp-diagnostics" aria-label="Errores del C# compartido">
          {shared.map((d, i) => (
            <li key={`${i}-${d.message}`} role="alert">
              {d.line !== undefined ? `Línea ${d.line}${d.column !== undefined ? `, columna ${d.column}` : ''}: ` : ''}
              {d.message}
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
