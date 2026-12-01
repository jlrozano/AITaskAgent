// Lista cronológica de turnos con autoscroll (en pausa si el usuario sube) y botón «Ir al final».
import type { Ref } from 'react';
import type { TurnDto } from '../../../api/types';
import { Button } from '../../../shared/ui';
import { useRun } from '../../../state';
import { userMessageText } from './sessionModel';
import { TurnView } from './TurnView';
import type { SessionController } from './useSessionController';
import { useStickToBottom } from './useStickToBottom';

export interface TranscriptProps {
  controller: SessionController;
  textProperty: string | null;
  onShowEvents: (turn: TurnDto) => void;
  /** Para devolver el foco aquí al enviar un mensaje. */
  focusRef: Ref<HTMLDivElement>;
}

export function Transcript({ controller, textProperty, onShowEvents, focusRef }: TranscriptProps) {
  const { session, pending } = controller;
  const run = useRun();
  const items = session?.items ?? [];
  const last = items.at(-1);
  const { ref, atBottom, onScroll, toEnd } = useStickToBottom<HTMLDivElement>([items.length, last?.status, last?.runId, run.events.length, pending]);

  return (
    <div className="runs-transcript-wrap">
      <div
        className="runs-transcript"
        ref={(node) => {
          ref.current = node;
          if (typeof focusRef === 'function') focusRef(node);
          else if (focusRef) (focusRef as { current: HTMLDivElement | null }).current = node;
        }}
        onScroll={onScroll}
        tabIndex={-1}
        role="region"
        aria-label="Conversación"
      >
        {items.length === 0 && pending === undefined && (
          <p className="muted runs-transcript__empty">Aún no hay mensajes. Escribe el primero para empezar la sesión.</p>
        )}
        <ol className="runs-turns">
          {items.map((turn) => (
            <TurnView key={turn.n} turn={turn} textProperty={textProperty} controller={controller} onShowEvents={onShowEvents} />
          ))}
          {pending !== undefined && (
            <li className="runs-turn" aria-label="Mensaje enviándose">
              <div className="runs-turn__user">
                <span className="runs-turn__who">Tú</span>
                <p className="runs-turn__text">{userMessageText(pending, textProperty)}</p>
              </div>
              <p className="muted">Enviando…</p>
            </li>
          )}
        </ol>
      </div>
      {!atBottom && (
        <Button size="sm" className="runs-transcript__end" onClick={toEnd}>
          Ir al final
        </Button>
      )}
    </div>
  );
}
