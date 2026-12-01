// Barra de sesión: título de la actual, «Nueva sesión», selector de las sesiones del workflow y borrado con
// confirmación (se pregunta si también se borra la conversación guardada).
import { useState } from 'react';
import { Button, Dialog } from '../../../shared/ui';
import { sessionOptionLabel } from './sessionModel';
import type { SessionController } from './useSessionController';

export function SessionBar({ controller }: { controller: SessionController }) {
  const { session, sessions, select, newSession, remove, busy } = controller;
  const [confirming, setConfirming] = useState(false);
  const known = session && !sessions.some((s) => s.id === session.id);

  const confirm = async (conversation: boolean) => {
    setConfirming(false);
    if (session) await remove(session.id, conversation);
  };

  return (
    <div className="runs-sessionbar" role="group" aria-label="Sesión">
      <span className="runs-sessionbar__title" title={session?.title}>
        {session ? session.title : 'Sesión nueva'}
      </span>
      <Button size="sm" onClick={newSession} disabled={busy || !session}>
        Nueva sesión
      </Button>
      <select
        aria-label="Sesiones de este workflow"
        className="runs-sessionbar__select"
        value={session?.id ?? ''}
        onChange={(e) => (e.target.value ? select(e.target.value) : newSession())}
        disabled={controller.sending}
      >
        <option value="">{sessions.length === 0 ? 'Sin sesiones guardadas' : 'Elegir sesión…'}</option>
        {session && known && <option value={session.id}>{session.title}</option>}
        {sessions.map((item) => (
          <option key={item.id} value={item.id}>
            {sessionOptionLabel(item)}
          </option>
        ))}
      </select>
      <Button size="sm" variant="ghost" onClick={() => setConfirming(true)} disabled={!session || controller.sending || controller.openTurn?.status === 'running'}>
        Borrar sesión
      </Button>
      <Dialog
        open={confirming}
        title="Borrar sesión"
        onClose={() => setConfirming(false)}
        footer={
          <>
            <Button onClick={() => setConfirming(false)}>Cancelar</Button>
            <Button onClick={() => void confirm(false)}>Borrar solo el historial</Button>
            <Button variant="danger" onClick={() => void confirm(true)}>
              Borrar historial y conversación
            </Button>
          </>
        }
      >
        <p>
          ¿Borrar la sesión «{session?.title}» con sus {session?.items.length ?? 0} turnos? Puedes borrar también la conversación guardada
          (<code>{session?.conversationId}</code>) o conservarla.
        </p>
      </Dialog>
    </div>
  );
}
