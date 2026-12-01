// Control «Workspace» de la cabecera (architecture §13.5): nombre y ruta abreviada del abierto (la completa, en el tooltip) y el
// diálogo «Abrir workspace». El navegador no puede explorar el disco: la ruta se escribe y la valida el servidor. Sin la ruta
// `GET /workspace` (servidor anterior), no se pinta.
import { useState } from 'react';
import { ApiError } from '../../api/client';
import type { OpenWorkspaceRequest } from '../../api/types';
import { Button, ConfirmDialog, Dialog, Field, useToast } from '../../shared/ui';
import { errorMessage, usePackages, useWorkspace } from '../../state';
import { abbreviatePath, folderName } from './pathText';

/** Una apertura que espera confirmación: por cambios sin enviar de la pantalla o por el 409 `unsaved_changes` del servidor. */
interface PendingOpen {
  request: OpenWorkspaceRequest;
  packages: { id: string; name: string }[];
}

export function WorkspaceControl() {
  const { info, open } = useWorkspace();
  const { dirty } = usePackages();
  const { show } = useToast();
  const [dialogOpen, setDialogOpen] = useState(false);
  const [path, setPath] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [pending, setPending] = useState<PendingOpen | null>(null);

  if (!info) return null;

  const close = () => {
    setDialogOpen(false);
    setPending(null);
    setError(null);
  };

  async function send(request: OpenWorkspaceRequest) {
    setBusy(true);
    setError(null);
    try {
      const next = await open(request);
      // El proveedor vuelve a montar la aplicación: este componente ya no es el mismo; el aviso sale del ToastProvider, que sigue.
      show(`Workspace abierto: ${next.name}.`, 'info');
    } catch (e) {
      if (e instanceof ApiError && e.code === 'unsaved_changes') {
        setPending({ request, packages: e.body.packages ?? [] });
      } else {
        setError(errorMessage(e));
      }
      setBusy(false);
    }
  }

  function submit(request: OpenWorkspaceRequest) {
    // Lo que hay sin enviar en pantalla (lienzo, borradores) no lo conoce el servidor: se confirma aquí antes de tirarlo.
    if (dirty) {
      setPending({ request, packages: [] });
      return;
    }
    void send(request);
  }

  const trimmed = path.trim();
  const git = info.gitRepository;
  return (
    <>
      <Button
        size="sm"
        variant="ghost"
        className="ws-control"
        onClick={() => setDialogOpen(true)}
        title={`${info.path}${git ? '\nDentro de un repositorio git: las claves cifradas podrían subirse.' : ''}`}
      >
        <span className="ws-control__label">Workspace:</span> <strong>{info.name}</strong>
        <span className="ws-control__path"> {abbreviatePath(info.path)}</span>
        {git && (
          <span className="ws-control__warn" aria-label="Dentro de un repositorio git">
            {' ⚠'}
          </span>
        )}
      </Button>
      <Dialog open={dialogOpen} title="Abrir workspace" onClose={close}>
        <dl className="ws-current">
          <dt>Abierto</dt>
          <dd>
            <strong>{info.name}</strong>
            {info.isSample && <span className="ws-badge"> ejemplo</span>}
            <br />
            <code>{info.path}</code>
          </dd>
        </dl>
        {git && (
          <p className="ws-git" role="alert">
            Este workspace está dentro de un repositorio: las claves cifradas podrían subirse. Repositorio: <code>{git}</code>
          </p>
        )}
        <Field label="Ruta del workspace" hint="Ruta absoluta de una carpeta. «Abrir» necesita un workspace existente; «Crear aquí» una carpeta nueva o vacía (se siembra con los ejemplos).">
          {(control) => (
            <input
              {...control}
              className="ws-path"
              type="text"
              value={path}
              placeholder={info.defaultPath}
              spellCheck={false}
              onChange={(e) => setPath(e.target.value)}
              onKeyDown={(e) => {
                if (e.key === 'Enter' && trimmed !== '') submit({ path: trimmed });
              }}
            />
          )}
        </Field>
        {error && (
          <p className="ws-error" role="alert">
            {error}
          </p>
        )}
        <div className="ws-actions">
          <Button variant="primary" busy={busy} disabled={trimmed === ''} onClick={() => submit({ path: trimmed })}>
            Abrir
          </Button>
          <Button busy={busy} disabled={trimmed === ''} onClick={() => submit({ path: trimmed, create: true })}>
            Crear aquí
          </Button>
        </div>
        <h3 className="ws-recent-title">Recientes</h3>
        {info.recent.length === 0 ? (
          <p className="muted">Todavía no has abierto ningún workspace desde aquí.</p>
        ) : (
          <ul className="ws-recent" aria-label="Workspaces recientes">
            {info.recent.map((recent) => (
              <li key={recent.path}>
                <button
                  type="button"
                  className="ws-recent__item"
                  disabled={busy || recent.current || !recent.exists}
                  title={recent.path}
                  onClick={() => submit({ path: recent.path })}
                >
                  <strong>{recent.name || folderName(recent.path)}</strong>
                  <span className="muted"> {abbreviatePath(recent.path, 48)}</span>
                  {recent.current && <span className="ws-badge"> abierto</span>}
                  {!recent.exists && <span className="ws-badge ws-badge--warn"> no existe</span>}
                </button>
              </li>
            ))}
          </ul>
        )}
      </Dialog>
      <ConfirmDialog
        open={pending !== null}
        title="Cambios sin guardar"
        danger
        confirmLabel="Descartar y abrir"
        onClose={() => setPending(null)}
        onConfirm={() => {
          if (!pending) return;
          const request = { ...pending.request, discard: true };
          setPending(null);
          void send(request);
        }}
      >
        <p>Al abrir otro workspace se cierran los paquetes abiertos y se pierde lo que no esté guardado.</p>
        {pending && pending.packages.length > 0 && (
          <ul>
            {pending.packages.map((p) => (
              <li key={p.id}>{p.name}</li>
            ))}
          </ul>
        )}
      </ConfirmDialog>
    </>
  );
}
