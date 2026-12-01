// «Paquetes NuGet» del paquete (§16): lo que declara el paquete (`manifest.requires.nuget`), el lock con las versiones exactas y los hashes
// (`nuget.lock.json`) y el botón que los resuelve. Declarar guarda en el paquete; restaurar es lo único que llega a los orígenes NuGet y
// exige confiar en el paquete (los DLL se cargan en el proceso del backend). Un paquete que el host ya trae no se descarga.
import { useCallback, useEffect, useState } from 'react';
import { ApiError } from '../../api/client';
import type { NugetNoteDto, NugetRequirementDto, NugetStateDto } from '../../api/types';
import { Button, useToast } from '../../shared/ui';
import { errorMessage, useApi, usePackages } from '../../state';

const STATUS_TEXT: Record<NugetStateDto['status'], string> = {
  none: 'El paquete no declara paquetes NuGet.',
  notRestored: 'Sin restaurar: el C# del paquete no compilará hasta que se restauren.',
  stale: 'El lock corresponde a otras declaraciones: hay que restaurar de nuevo.',
  ready: 'Restaurado.',
};

const same = (a: NugetRequirementDto[], b: NugetRequirementDto[]) => JSON.stringify(a) === JSON.stringify(b);

export function NugetSection() {
  const api = useApi();
  const { current, persisted, ensureTrusted, refreshTrust } = usePackages();
  const { show } = useToast();
  const packageId = current?.id ?? null;
  const readOnly = current?.readOnly ?? false;
  const [state, setState] = useState<NugetStateDto | null>(null);
  const [rows, setRows] = useState<NugetRequirementDto[]>([]);
  const [notes, setNotes] = useState<NugetNoteDto[]>([]);
  const [busy, setBusy] = useState<'save' | 'restore' | null>(null);
  const [error, setError] = useState<string | null>(null);

  const adopt = useCallback((next: NugetStateDto) => {
    setState(next);
    setRows(next.requires);
  }, []);

  useEffect(() => {
    if (!packageId) return;
    let alive = true;
    api
      .getNuget(packageId)
      .then((next) => alive && (adopt(next), setError(null), setNotes([])))
      .catch((e: unknown) => alive && setError(errorMessage(e)));
    return () => {
      alive = false;
    };
  }, [api, packageId, current?.editId, adopt]);

  const dirty = state !== null && !same(rows, state.requires);

  const patch = (index: number, change: Partial<NugetRequirementDto>) => setRows((all) => all.map((r, i) => (i === index ? { ...r, ...change } : r)));

  const save = useCallback(async (): Promise<boolean> => {
    if (!packageId) return false;
    setBusy('save');
    try {
      const next = await persisted(() => api.saveNuget(packageId, rows.map((r) => ({ id: r.id.trim(), version: r.version.trim() }))));
      adopt(next);
      setError(null);
      // Antes de pedir confianza: el diálogo tiene que enseñar (y confirmar con el hash de) lo que acaba de quedar declarado.
      await refreshTrust();
      return true;
    } catch (e) {
      setError(errorMessage(e));
      return false;
    } finally {
      setBusy(null);
    }
  }, [adopt, api, packageId, persisted, refreshTrust, rows]);

  const restore = useCallback(
    async (force: boolean) => {
      if (!packageId) return;
      if (dirty && !(await save())) return;
      setBusy('restore');
      try {
        // Restaurar descarga código que se cargará en el backend: en un paquete ajeno se pregunta primero (y de nuevo si el servidor dice que no).
        if (!(await ensureTrusted())) return;
        let next: NugetStateDto;
        try {
          next = await api.restoreNuget(packageId, force);
        } catch (e) {
          if (!(e instanceof ApiError && e.code === 'untrusted_package' && (await ensureTrusted({ force: true, trust: e.body.trust })))) throw e;
          next = await api.restoreNuget(packageId, force);
        }
        adopt(next);
        setNotes(next.notes ?? []);
        setError(null);
        void refreshTrust();
        show(next.resolved === false ? 'Paquetes NuGet comprobados: el lock ya era el vigente.' : 'Paquetes NuGet restaurados y bloqueados en el paquete.', 'success');
      } catch (e) {
        setError(errorMessage(e));
      } finally {
        setBusy(null);
      }
    },
    [adopt, api, dirty, ensureTrusted, packageId, refreshTrust, save, show],
  );

  if (!packageId) return null;
  const lock = state?.lock ?? null;
  return (
    <section aria-label="Paquetes NuGet">
      <h4 className="inspector-subtitle">Paquetes NuGet</h4>
      <p className="inspector-note">
        Librerías que usa el C# del paquete. La versión es una versión o un rango de NuGet (<code>1.2.3</code> es «1.2.3 o superior», <code>[1.2.3]</code> exacta); no se
        admiten versiones flotantes. Al restaurar se fijan las versiones exactas y sus hashes en el paquete; se cargan en el proceso del backend, con sus permisos.
      </p>
      {error && (
        <p className="inspector-warning" role="alert">
          {error}
        </p>
      )}
      {state && state.sources.length === 0 && (
        <p className="inspector-note" role="note">
          No hay orígenes NuGet configurados (añádelos en «Ajustes» o en <code>WorkflowDesigner:NuGetSources</code>): solo se puede usar lo que ya esté en la caché.
        </p>
      )}
      {state && state.sources.length > 0 && (
        <p className="muted" aria-label="Orígenes NuGet">
          Orígenes: {state.sources.join('; ')}
        </p>
      )}
      <ul className="nuget-rows" aria-label="Paquetes declarados">
        {rows.map((row, index) => (
          <li key={index} className="nuget-row">
            <input
              type="text"
              aria-label={`Id del paquete ${index + 1}`}
              placeholder="Humanizer.Core"
              value={row.id}
              disabled={readOnly}
              onChange={(e) => patch(index, { id: e.target.value })}
            />
            <input
              type="text"
              aria-label={`Versión del paquete ${index + 1}`}
              placeholder="2.14.1"
              value={row.version}
              disabled={readOnly}
              onChange={(e) => patch(index, { version: e.target.value })}
            />
            <Button onClick={() => setRows((all) => all.filter((_, i) => i !== index))} disabled={readOnly} aria-label={`Quitar el paquete ${index + 1}`}>
              Quitar
            </Button>
          </li>
        ))}
      </ul>
      <div className="inspector-actions">
        <Button onClick={() => setRows((all) => [...all, { id: '', version: '' }])} disabled={readOnly}>
          Añadir paquete
        </Button>
        <Button onClick={() => void save()} busy={busy === 'save'} disabled={!dirty || readOnly || busy !== null}>
          Guardar paquetes
        </Button>
        <Button
          variant="primary"
          onClick={() => void restore(false)}
          busy={busy === 'restore'}
          disabled={readOnly || busy !== null || rows.length === 0 || (!dirty && state?.status === 'ready')}
        >
          Restaurar
        </Button>
        {state?.status === 'ready' && !dirty && (
          <Button onClick={() => void restore(true)} disabled={readOnly || busy !== null}>
            Resolver de nuevo
          </Button>
        )}
        {dirty && <span className="muted"> Cambios sin guardar.</span>}
      </div>
      {state && !dirty && <p aria-label="Estado de NuGet">{STATUS_TEXT[state.status]}</p>}
      {lock && state?.status === 'ready' && !dirty && (
        <ul className="nuget-lock" aria-label="Lock de NuGet">
          {lock.packages.map((p) => (
            <li key={p.id} data-package={p.id}>
              <strong>{p.id}</strong> {p.version}
              {!p.direct && <span className="muted"> (dependencia)</span>}{' '}
              <span className="trust-csharp__hash">{p.hash.replace(/^sha512-/, 'sha512 ').slice(0, 19)}</span>
            </li>
          ))}
          {lock.provided.map((p) => (
            <li key={`host-${p.id}`} className="muted" data-provided={p.id}>
              {p.id} {p.version} (lo trae el backend)
            </li>
          ))}
        </ul>
      )}
      {notes.filter((n) => n.level === 'warning').length > 0 && (
        <ul className="inspector-errors" aria-label="Avisos de NuGet">
          {notes
            .filter((n) => n.level === 'warning')
            .map((n, i) => (
              <li key={i} role="note">
                {n.message}
              </li>
            ))}
        </ul>
      )}
    </section>
  );
}
