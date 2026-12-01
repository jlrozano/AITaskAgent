// Diálogos que piden una decisión al usuario sobre el paquete abierto: conflicto al guardar (409), recuperar una copia
// de trabajo huérfana y confiar en un paquete ajeno antes de ejecutarlo. El estado vive en `usePackages().prompt`.
import { useState } from 'react';
import { Button, Dialog, useToast } from '../../shared/ui';
import { errorMessage, isTrustSummaryEmpty, trustSummary, usePackages } from '../../state';
import { NameDialog } from './NameDialog';
import { formatUpdatedAt } from './packageNames';

export function PackagePrompts() {
  const { prompt } = usePackages();
  if (!prompt) return null;
  switch (prompt.kind) {
    case 'conflict':
      return <ConflictDialog reason={prompt.reason} savedAt={prompt.savedAt} />;
    case 'recovery':
      return <RecoveryDialog name={prompt.name} />;
    case 'trust':
      return <TrustDialog />;
  }
}

/** El zip cambió por fuera desde que se abrió: sobrescribir, guardar como o recargar descartando los cambios propios. */
function ConflictDialog({ reason, savedAt }: { reason: 'modified' | 'deleted'; savedAt?: string }) {
  const { current, list, dismissPrompt, save, saveAs, reload } = usePackages();
  const { show } = useToast();
  const [naming, setNaming] = useState(false);
  const fail = (e: unknown) => show(errorMessage(e), 'error');

  if (naming) {
    return (
      <NameDialog
        title="Guardar como"
        initial=""
        existing={list.map((p) => p.name)}
        confirmLabel="Guardar"
        onClose={() => setNaming(false)}
        onConfirm={(name) => {
          dismissPrompt();
          saveAs(name).then(() => show(`Guardado como «${name}».`, 'success'), fail);
        }}
      />
    );
  }
  return (
    <Dialog
      open
      title="El paquete ha cambiado en el disco"
      onClose={dismissPrompt}
      footer={
        <>
          <Button onClick={dismissPrompt}>Cancelar</Button>
          <Button onClick={() => void reload().catch(fail)}>Recargar (descartar mis cambios)</Button>
          <Button onClick={() => setNaming(true)}>Guardar como…</Button>
          <Button
            variant="danger"
            onClick={() => {
              dismissPrompt();
              save({ force: true }).then((outcome) => outcome === 'saved' && show(`«${current?.name}» guardado.`, 'success'), fail);
            }}
          >
            Sobrescribir
          </Button>
        </>
      }
    >
      <p role="alert">
        {reason === 'deleted'
          ? `«${current?.name}» se ha borrado del disco desde que lo abriste.`
          : `«${current?.name}» se ha modificado fuera del diseñador${savedAt ? ` (última escritura: ${formatUpdatedAt(savedAt)})` : ''} desde que lo abriste.`}
      </p>
      <p>Sobrescribir deja tus cambios y pierde los del disco; «Guardar como…» conserva ambos; recargar descarta lo tuyo.</p>
    </Dialog>
  );
}

/** Hay cambios sin guardar de una sesión anterior (el navegador se cerró o el servidor se reinició). */
function RecoveryDialog({ name }: { name: string }) {
  const { resolveRecovery } = usePackages();
  return (
    <Dialog
      open
      title="Cambios sin guardar de una sesión anterior"
      onClose={() => resolveRecovery(null)}
      footer={
        <>
          <Button onClick={() => resolveRecovery(null)}>Cancelar</Button>
          <Button variant="danger" onClick={() => resolveRecovery('discard')}>
            Descartar los cambios
          </Button>
          <Button variant="primary" onClick={() => resolveRecovery('recover')}>
            Recuperar los cambios
          </Button>
        </>
      }
    >
      <p>
        «{name}» se quedó abierto con cambios sin guardar. Puedes recuperarlos (quedan sin guardar hasta que pulses Guardar) o descartarlos y abrir el paquete tal
        como está en el disco.
      </p>
    </Dialog>
  );
}

/** Un paquete ajeno puede arrancar procesos (MCP Stdio) y tocar carpetas: se muestra qué antes de la primera ejecución (§8). */
function TrustDialog() {
  const { current, dismissPrompt, resolveTrust } = usePackages();
  const { show } = useToast();
  const [busy, setBusy] = useState(false);
  const trust = current?.trust ?? null;
  const summary = trustSummary(trust);

  const accept = async () => {
    setBusy(true);
    try {
      await resolveTrust(true);
    } catch (e) {
      show(errorMessage(e), 'error');
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog
      open
      title={`¿Confiar en «${current?.name ?? 'el paquete'}»?`}
      onClose={dismissPrompt}
      footer={
        <>
          <Button onClick={dismissPrompt}>Cancelar</Button>
          <Button variant="primary" onClick={() => void accept()} busy={busy}>
            Confiar y ejecutar
          </Button>
        </>
      }
    >
      <p role="alert">Este paquete no lo has creado tú. Ejecutarlo equivale a ejecutar su código con tu usuario. Esto es lo que puede hacer:</p>
      {summary.commands.length > 0 && (
        <section aria-label="Procesos que arrancaría">
          <h3>Procesos (MCP Stdio)</h3>
          <ul>
            {summary.commands.map((c) => (
              <li key={`${c.server}:${c.command}`}>
                <strong>{c.server}</strong>: <code>{c.command || '(sin comando)'}</code>
              </li>
            ))}
          </ul>
        </section>
      )}
      {summary.exec.length > 0 && (
        <section aria-label="Comandos externos">
          <h3>Comandos externos (ExecStep)</h3>
          <ul className="trust-exec">
            {summary.exec.map((c) => (
              <li key={c.stepId} data-step={c.stepId}>
                <strong>{c.stepId}</strong>: <code>{c.executable || '(sin ejecutable)'}</code>
                {c.args.length > 0 ? (
                  <ol aria-label={`Argumentos de ${c.stepId}`} className="trust-exec__args">
                    {c.args.map((a, i) => (
                      <li key={i}>
                        <code>{a.text}</code>
                        {a.dynamic && <span className="trust-exec__dynamic"> (dinámico: se conoce al ejecutar)</span>}
                      </li>
                    ))}
                  </ol>
                ) : (
                  <span className="muted"> sin argumentos</span>
                )}
                {c.workingDirectory && (
                  <p className="trust-exec__line">
                    Directorio de trabajo: <code>{c.workingDirectory}</code>
                    {c.workingDirectoryDynamic && <span className="trust-exec__dynamic"> (dinámico)</span>}
                  </p>
                )}
                {c.envNames.length > 0 && (
                  <p className="trust-exec__line">
                    Variables de entorno que fija (solo nombres): <code>{c.envNames.join(', ')}</code>
                  </p>
                )}
                {c.inheritsAllEnvironment && (
                  <p className="trust-exec__line trust-exec__warn" role="note">
                    Hereda TODO el entorno del backend (claves incluidas).
                  </p>
                )}
              </li>
            ))}
          </ul>
        </section>
      )}
      {(summary.csharp.steps.length > 0 || summary.csharp.shared !== null) && (
        <section aria-label="Código C#">
          <h3>Código C# (se ejecuta en el proceso del backend, con sus permisos)</h3>
          <ul className="trust-csharp">
            {summary.csharp.steps.map((s) => (
              <li key={s.stepId ?? 'step'} data-step={s.stepId ?? undefined}>
                <strong>{s.stepId}</strong>: {s.lineCount} {s.lineCount === 1 ? 'línea' : 'líneas'} <span className="trust-csharp__hash">sha256 {s.sha256.slice(0, 12)}</span>
                <pre className="trust-csharp__code" tabIndex={0}>
                  <code>{s.code}</code>
                </pre>
              </li>
            ))}
            {summary.csharp.shared !== null && (
              <li data-shared="true">
                <strong>csharp/shared.cs</strong>: {summary.csharp.shared.lineCount} {summary.csharp.shared.lineCount === 1 ? 'línea' : 'líneas'}{' '}
                <span className="trust-csharp__hash">sha256 {summary.csharp.shared.sha256.slice(0, 12)}</span>
                <pre className="trust-csharp__code" tabIndex={0}>
                  <code>{summary.csharp.shared.code}</code>
                </pre>
              </li>
            )}
          </ul>
        </section>
      )}
      {summary.nuget.length > 0 && (
        <section aria-label="Paquetes NuGet">
          <h3>Paquetes NuGet (se cargan en el proceso del backend, con sus permisos)</h3>
          <ul className="trust-nuget">
            {summary.nuget.map((n) => (
              <li key={n.id} data-package={n.id}>
                <strong>{n.id}</strong> {n.version}
                {!n.direct && <span className="muted"> (dependencia)</span>}{' '}
                {n.hash ? <span className="trust-csharp__hash">{n.hash.replace(/^sha512-/, 'sha512 ').slice(0, 19)}</span> : <span className="muted">(sin restaurar: aún no hay hash)</span>}
              </li>
            ))}
          </ul>
        </section>
      )}
      {(summary.scripts.hostFunctions.length > 0 || summary.scripts.libraries.length > 0) && (
        <section aria-label="JavaScript">
          <h3>JavaScript de los scripts</h3>
          {summary.scripts.hostFunctions.length > 0 && (
            <>
              <p className="trust-exec__line trust-exec__warn" role="note">
                Pide funciones del servidor (host): con tu confirmación sus scripts podrán llamarlas, con tus permisos.
              </p>
              <ul className="trust-scripts-host">
                {summary.scripts.hostFunctions.map((f) => (
                  <li key={f.name} data-host-function={f.name}>
                    <code>{f.name}</code>
                    {f.description ? <span className="muted"> {f.description}</span> : null}{' '}
                    <span className="trust-csharp__hash">{f.granted ? 'este servidor se la concede' : 'este servidor NO la concede'}</span>
                  </li>
                ))}
              </ul>
            </>
          )}
          {summary.scripts.libraries.length > 0 && (
            <ul className="trust-csharp" aria-label="Librerías JS">
              {summary.scripts.libraries.map((l) => (
                <li key={l.name} data-library={l.name}>
                  <strong>{l.name}</strong>: {l.lineCount} {l.lineCount === 1 ? 'línea' : 'líneas'} <span className="trust-csharp__hash">sha256 {l.sha256.slice(0, 12)}</span>
                  <pre className="trust-csharp__code" tabIndex={0}>
                    <code>{l.code}</code>
                  </pre>
                </li>
              ))}
            </ul>
          )}
        </section>
      )}
      {summary.plugins.length > 0 && (
        <section aria-label="Plugins">
          <h3>Plugins (su código se ejecuta en el proceso del backend, con sus permisos y sus claves en memoria)</h3>
          <ul className="trust-extensions">
            {summary.plugins.map((p) => (
              <li key={p.id} data-plugin={p.id}>
                <strong>{p.id}</strong> {p.version} <span className="trust-csharp__hash">{p.origin === 'nuget' ? 'NuGet' : 'Carpeta'}</span>
                {p.sha512 && <span className="trust-csharp__hash"> {p.sha512.slice(0, 19)}…</span>}
                {p.folder && (
                  <p className="trust-exec__line">
                    Carpeta: <code>{p.folder}</code> ({p.scope === 'explicit' ? 'indicada en la configuración' : p.scope === 'workspace' ? 'carpeta plugins del workspace' : p.scope === 'install' ? 'carpeta plugins de la instalación' : 'carpeta de plugins'})
                  </p>
                )}
                <p className="trust-exec__line">
                  Steps de este paquete que lo usan: <code>{p.steps.join(', ')}</code>
                </p>
              </li>
            ))}
          </ul>
          <p className="trust-exec__line trust-exec__warn" role="note">
            El código de un plugin no está revisado por el diseñador: confía solo si conoces su origen.
          </p>
        </section>
      )}
      {summary.urls.length > 0 && (
        <section aria-label="Servidores remotos">
          <h3>Servidores MCP remotos</h3>
          <ul>
            {summary.urls.map((u) => (
              <li key={`${u.server}:${u.url}`}>
                <strong>{u.server}</strong> ({u.transport}): <code>{u.url || '(sin URL)'}</code>
              </li>
            ))}
          </ul>
        </section>
      )}
      {summary.folders.length > 0 && (
        <section aria-label="Carpetas con acceso de lectura y escritura">
          <h3>Carpetas con lectura y escritura (FileTools)</h3>
          <ul>
            {summary.folders.map((folder) => (
              <li key={folder}>
                <code>{folder}</code>
              </li>
            ))}
          </ul>
        </section>
      )}
      {isTrustSummaryEmpty(summary) && <p className="muted">No declara servidores MCP, carpetas de FileTools, comandos externos, código C# ni paquetes NuGet. Sus steps de script siguen ejecutándose.</p>}
    </Dialog>
  );
}
