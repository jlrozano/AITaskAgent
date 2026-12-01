import type { TrustRequestDto } from '../../api/types';
import { Button, Dialog } from '../../shared/ui';
import { describeHookKind, describeTrustKind, ORIGIN_TEXT } from './pluginModel';

export interface PluginTrustDialogProps {
  /** Lo que se cargaría, tal como lo mostró el servidor; null = cerrado. */
  request: TrustRequestDto | null;
  /** Lo anterior que se aprobó ya no vale (cambió o caducó): se muestra el nuevo contenido y se vuelve a pedir. */
  stale: string | null;
  busy: boolean;
  /** Fallo al confiar (red, 400) que no cierra el diálogo. */
  error: string | null;
  onTrust: () => void;
  onCancel: () => void;
}

/** Segundo paso de la instalación: muestra qué se va a cargar (hashes y aportaciones incluidos) y exige confiar de forma explícita. */
export function PluginTrustDialog({ request, stale, busy, error, onTrust, onCancel }: PluginTrustDialogProps) {
  const contributions = request?.contributions ?? null;
  return (
    <Dialog
      open={request !== null}
      title="Confiar en un plugin"
      onClose={onCancel}
      className="pl-trust"
      footer={
        <>
          <Button onClick={onCancel}>Cancelar</Button>
          <Button variant="primary" busy={busy} onClick={onTrust}>
            Confiar e instalar
          </Button>
        </>
      }
    >
      {request && (
        <div className="pl-trust__body">
          <p className="pl-trust__warning" role="alert">
            <strong>Este plugin ejecuta código en el proceso del backend.</strong> Sin aislamiento: con los mismos permisos que el resto de la aplicación. Instálalo solo si
            confías en quien lo publica y en lo que ves aquí.
          </p>
          {stale && (
            <p className="pl-trust__stale" role="alert">
              {stale} Esto es lo que hay ahora: revísalo antes de confiar.
            </p>
          )}
          {error && (
            <p className="pl-trust__error" role="alert">
              {error}
            </p>
          )}
          <p className="muted">{describeTrustKind(request.kind)}</p>
          <dl className="pl-trust__facts">
            <dt>Plugin</dt>
            <dd>
              <code>{request.id}</code>
            </dd>
            <dt>Versión</dt>
            <dd>
              <code>{request.version}</code>
            </dd>
            <dt>Origen</dt>
            <dd>
              <span className="pl-badge pl-badge--origin">{ORIGIN_TEXT[request.origin]}</span>
            </dd>
            {request.folder && (
              <>
                <dt>Carpeta</dt>
                <dd>
                  <code className="pl-trust__hash">{request.folder}</code>
                </dd>
              </>
            )}
            <dt>{request.origin === 'folder' ? 'SHA-512 del árbol' : 'SHA-512 del .nupkg'}</dt>
            <dd>
              <code className="pl-trust__hash">{request.sha512}</code>
            </dd>
          </dl>
          {request.origin === 'folder' && (
            <p className="muted">El hash cubre todos los ficheros de la carpeta: si cambia uno, el plugin vuelve a pedir confianza.</p>
          )}

          {contributions && (
            <section aria-label="Qué aporta" className="pl-trust__contrib">
              <h3>Qué aporta (leído sin cargarlo)</h3>
              <ContributionList title="Pasos" items={(contributions.steps ?? []).map((s) => ({ key: s.tag, main: s.tag, detail: s.type }))} />
              <ContributionList title="Tools" items={[...(contributions.tools ?? []), ...(contributions.toolSources ?? [])].map((t) => ({ key: t.type, main: t.type }))} />
              <ContributionList
                title="Hooks y validadores"
                items={(contributions.hooks ?? []).map((h) => ({ key: `${h.kind}:${h.name}`, main: h.name, detail: describeHookKind(h.kind) }))}
              />
              <ContributionList title="Tipos de respuesta" items={(contributions.responseTypes ?? []).map((r) => ({ key: r.name, main: r.name }))} />
              <ContributionList title="Plantillas" items={(contributions.templateSources ?? []).map((t) => ({ key: t.type, main: t.type }))} />
              <ContributionList title="Configuración" items={contributions.configuration ? [{ key: contributions.configuration.type, main: contributions.configuration.type }] : []} />
              {contributions.extension && (
                <p className="muted" data-testid="trust-extension">
                  Punto de entrada: <code>IExtension</code> <code>{contributions.extension.type}</code>. Lo de arriba se leyó de los metadatos y es una vista previa: el código del plugin
                  (su constructor, <code>Info()</code> y <code>Register</code>) solo se ejecuta después de que apruebes, y lo que registre de verdad es lo que se usa.
                </p>
              )}
              {!contributions.extension && (contributions.extensions ?? []).length > 1 && (
                <p className="pl-warning" role="alert">
                  Trae {contributions.extensions!.length} clases <code>IExtension</code> (<code>{contributions.extensions!.join(', ')}</code>) y <code>plugin.json</code> no nombra
                  cuál es el punto de entrada: no se podrá cargar.
                </p>
              )}
            </section>
          )}

          <section aria-label="Dependencias">
            <h3>Dependencias ({request.dependencies.length})</h3>
            {request.dependencies.length === 0 ? (
              <p className="muted">No trae dependencias propias.</p>
            ) : (
              <ul className="pl-trust__list">
                {request.dependencies.map((d) => (
                  <li key={`${d.id}@${d.version}`}>
                    <code>
                      {d.id} {d.version}
                    </code>
                    <code className="pl-trust__hash">{d.sha512}</code>
                  </li>
                ))}
              </ul>
            )}
          </section>
          <section aria-label="Ensamblados">
            <h3>Ensamblados que se pueden cargar ({request.assemblies.length})</h3>
            <ul className="pl-trust__assemblies">
              {request.assemblies.map((a) => (
                <li key={a}>
                  <code>{a}</code>
                </li>
              ))}
            </ul>
          </section>
          {request.nativeLibraries && request.nativeLibraries.length > 0 && (
            <section aria-label="Bibliotecas nativas">
              <h3>Bibliotecas nativas ({request.nativeLibraries.length})</h3>
              <ul className="pl-trust__assemblies">
                {request.nativeLibraries.map((a) => (
                  <li key={a}>
                    <code>{a}</code>
                  </li>
                ))}
              </ul>
            </section>
          )}
        </div>
      )}
    </Dialog>
  );
}

function ContributionList({ title, items }: { title: string; items: { key: string; main: string; detail?: string }[] }) {
  if (items.length === 0) return null;
  return (
    <details className="pl-trust__group" open>
      <summary>
        {title} ({items.length})
      </summary>
      <ul className="pl-trust__chips" aria-label={title}>
        {items.map((item) => (
          <li key={item.key}>
            <code>{item.main}</code>
            {item.detail && <span className="muted"> {item.detail}</span>}
          </li>
        ))}
      </ul>
    </details>
  );
}
