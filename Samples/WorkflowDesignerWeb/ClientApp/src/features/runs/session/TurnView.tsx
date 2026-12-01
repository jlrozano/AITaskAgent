// Un turno del transcript: mensaje del usuario, respuesta (o su estado) y una línea de metadatos con «ver eventos».
import type { TurnDto } from '../../../api/types';
import { turnMeta, userMessageText } from './sessionModel';
import { TurnReply } from './TurnReply';
import type { SessionController } from './useSessionController';

export interface TurnViewProps {
  turn: TurnDto;
  textProperty: string | null;
  controller: SessionController;
  onShowEvents: (turn: TurnDto) => void;
}

export function TurnView({ turn, textProperty, controller, onShowEvents }: TurnViewProps) {
  const meta = turnMeta(turn);
  return (
    <li className="runs-turn" aria-label={`Turno ${turn.n}`}>
      <div className="runs-turn__user">
        <span className="runs-turn__who">Tú</span>
        <p className="runs-turn__text">{userMessageText(turn.input, textProperty)}</p>
      </div>
      <div className={`runs-turn__reply runs-turn__reply--${turn.status}`}>
        <span className="runs-turn__who">Workflow</span>
        <TurnReply turn={turn} controller={controller} />
      </div>
      {turn.warnings && turn.warnings.length > 0 && (
        <p className="runs-turn__meta">Memoria no arrastrada: {turn.warnings.join(', ')}.</p>
      )}
      <p className="runs-turn__meta">
        Turno {turn.n}
        {meta.map((part) => ` · ${part}`)}
        {' · '}
        <button type="button" className="runs-link" onClick={() => onShowEvents(turn)} aria-label={`Ver eventos del turno ${turn.n}`}>
          ver eventos
        </button>
      </p>
    </li>
  );
}
