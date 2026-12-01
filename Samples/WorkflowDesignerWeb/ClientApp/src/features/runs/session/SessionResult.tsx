// Pestaña «Resultado» en modo sesión: barra de sesión, transcript y cuadro de mensaje. Compone; la lógica está en
// useSessionController (estado y servidor) y en los módulos de esta carpeta.
import { useMemo, useRef } from 'react';
import type { TurnDto } from '../../../api/types';
import type { RunController } from '../useRunController';
import { MessageBox } from './MessageBox';
import './session.css';
import { SessionBar } from './SessionBar';
import { singleTextProperty } from './sessionModel';
import { Transcript } from './Transcript';
import type { SessionController } from './useSessionController';

const STATE_TEXT: Record<TurnDto['status'], string> = {
  running: 'en curso',
  completed: 'completado',
  failed: 'fallido',
  cancelled: 'cancelado',
  suspended: 'esperando información',
};

export interface SessionResultProps {
  session: SessionController;
  runInput: RunController['runInput'];
  /** Enfoca la pestaña Eventos (tras enganchar el run del turno). */
  onShowEvents: () => void;
}

export function SessionResult({ session, runInput, onShowEvents }: SessionResultProps) {
  const transcript = useRef<HTMLDivElement | null>(null);
  const textProperty = useMemo(() => singleTextProperty(runInput.schema), [runInput.schema]);
  const last = session.session?.items.at(-1);

  const showEvents = (turn: TurnDto) => {
    if (session.showEvents(turn)) onShowEvents();
  };

  return (
    <div className="runs-session">
      <SessionBar controller={session} />
      <Transcript controller={session} textProperty={textProperty} onShowEvents={showEvents} focusRef={transcript} />
      <p className="visually-hidden" aria-live="polite" aria-atomic="true">
        {last ? `Turno ${last.n} ${STATE_TEXT[last.status]}` : ''}
      </p>
      <MessageBox controller={session} runInput={runInput} textProperty={textProperty} onSent={() => transcript.current?.focus()} />
    </div>
  );
}
