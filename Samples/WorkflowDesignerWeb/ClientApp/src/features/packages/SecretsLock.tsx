// Candado de claves en la cabecera (especificación §5.4): estado real de `GET /secrets/status` y diálogo de contraseña
// maestra. Sin la ruta (servidor anterior a P2), no se pinta. El diálogo también lo abren las operaciones que dan 423
// (`useSecrets().withUnlock`), por eso el estado vive en `SecretsProvider` y este componente es solo su anfitrión.
import { useEffect, useRef } from 'react';
import type { SecretsStatusDto } from '../../api/types';
import { Button, Dialog, useToast } from '../../shared/ui';
import { errorMessage, usePackages, useSecrets } from '../../state';
import { UnlockForm } from './UnlockForm';

const SOURCE_TEXT: Record<NonNullable<SecretsStatusDto['source']>, string> = {
  environment: 'la variable de entorno del servidor',
  configuration: 'la configuración del servidor',
  session: 'la contraseña introducida en esta sesión',
};

/** `locked` solo si hay claves cifradas que no se pueden leer; sin claves cifradas no hay nada que bloquear. */
export function secretsLabel(status: SecretsStatusDto): string {
  if (status.unlocked) return 'Claves: desbloqueadas';
  return status.hasEncryptedSecrets ? 'Claves: bloqueadas' : 'Claves: sin contraseña';
}

export function SecretsLock() {
  const { status, locked, dialog, refresh, openDialog, closeDialog, lock, registerHost } = useSecrets();
  const { current } = usePackages();
  const { show } = useToast();

  // Hay anfitrión del diálogo solo si hay candado: sin él, una operación con 423 no esperaría a nadie.
  const hasStatus = status !== null;
  useEffect(() => (hasStatus ? registerHost() : undefined), [hasStatus, registerHost]);

  // Se vuelve a pedir al abrir otro paquete: puede traer claves cifradas (la primera lectura ya la hizo el proveedor).
  const first = useRef(true);
  useEffect(() => {
    if (first.current) {
      first.current = false;
      return;
    }
    void refresh();
  }, [refresh, current?.id]);

  if (!status) return null;
  return (
    <>
      <Button size="sm" variant={locked ? 'primary' : 'ghost'} onClick={() => openDialog()} title="Estado de las claves cifradas y contraseña maestra">
        {secretsLabel(status)}
      </Button>
      <Dialog open={dialog !== null} title="Claves cifradas" onClose={closeDialog}>
        <dl className="pk-status">
          <dt>Estado</dt>
          <dd>{status.unlocked ? 'Desbloqueadas' : 'Bloqueadas'}</dd>
          <dt>Origen de la contraseña</dt>
          <dd>{status.source ? SOURCE_TEXT[status.source] : 'ninguno'}</dd>
          <dt>Paquetes con claves cifradas</dt>
          <dd>{status.hasEncryptedSecrets ? 'sí' : 'no'}</dd>
        </dl>
        {dialog?.reason && <p className="pk-reason">{dialog.reason}</p>}
        {locked && <p role="alert">Hay claves cifradas y el servidor no tiene la contraseña maestra: los workflows con steps LLM no se podrán ejecutar.</p>}
        {status.unlocked ? (
          <>
            <p className="muted">
              El servidor guarda la contraseña solo en memoria. Bloquear la olvida
              {status.source === 'session' ? '.' : ' hasta que se reinicie el servidor (venga de su configuración o de una variable de entorno).'}
            </p>
            <div className="pk-unlock__buttons">
              <Button onClick={closeDialog}>Cerrar</Button>
              <Button
                variant="danger"
                onClick={() => {
                  lock().then(
                    () => show('Claves bloqueadas.', 'info'),
                    (e: unknown) => show(errorMessage(e), 'error'),
                  );
                }}
              >
                Bloquear
              </Button>
            </div>
          </>
        ) : (
          <UnlockForm firstTime={status.firstTime === true} />
        )}
      </Dialog>
    </>
  );
}
