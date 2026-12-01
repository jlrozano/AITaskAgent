// Lo que responde el sistema en un turno según su estado: progreso, pregunta pendiente, respuesta, error o cancelado.
import type { TurnDto } from '../../../api/types';
import { Button } from '../../../shared/ui';
import { useRun } from '../../../state';
import { ResponseEditor } from '../ResponseEditor';
import { formatReviewData } from '../suspension';
import { useResumeAction } from '../useResumeAction';
import { TurnAnswer } from './TurnAnswer';
import type { SessionController } from './useSessionController';

function TurnProgress({ turn, controller }: { turn: TurnDto; controller: SessionController }) {
  const run = useRun();
  const steps = run.runId === turn.runId || run.resumedFrom === turn.runId ? Object.entries(run.stepStates) : [];
  const running = steps.filter(([, info]) => info.state === 'running').map(([id]) => id);
  const done = steps.filter(([, info]) => info.state === 'ok').length;
  return (
    <div className="runs-progress">
      <span className="runs-progress__dots" aria-hidden="true">
        <i />
        <i />
        <i />
      </span>
      <span className="runs-progress__text">
        {turn.resumedFrom ? 'Reanudado, procesando' : 'Procesando'}
        {running.length > 0 && <> · en curso: {running.join(', ')}</>}
        {done > 0 && <> · {done} {done === 1 ? 'step completado' : 'steps completados'}</>}
      </span>
      <Button size="sm" onClick={() => void controller.stop(turn)}>
        Detener
      </Button>
    </div>
  );
}

function TurnSuspension({ turn, controller }: { turn: TurnDto; controller: SessionController }) {
  const action = useResumeAction();
  const suspension = turn.suspension;
  const review = formatReviewData(suspension?.dataToReview);
  return (
    <section className="runs-turn__suspension" aria-label={`Turno ${turn.n} esperando información`}>
      <p className="runs-turn__ask">
        <strong>Esperando información</strong>
        {suspension?.stepId && (
          <>
            {' '}
            en <code>{suspension.stepId}</code>
          </>
        )}
      </p>
      {suspension?.rejectionReason && (
        <p className="runs-suspension__rejection" role="alert">
          Respuesta rechazada: {suspension.rejectionReason} Vuelve a responder.
        </p>
      )}
      <p className="runs-suspension__message">{suspension?.message ?? 'La ejecución espera información.'}</p>
      {review !== null && (
        <pre className="runs-suspension__data" aria-label="Datos a revisar">
          {review}
        </pre>
      )}
      <ResponseEditor label={`Respuesta al turno ${turn.n}`} runId={turn.runId} action={action} rows={2} />
      <Button size="sm" variant="ghost" onClick={() => void controller.discard(turn)}>
        Descartar
      </Button>
    </section>
  );
}

export function TurnReply({ turn, controller }: { turn: TurnDto; controller: SessionController }) {
  const run = useRun();
  // Recién reanudado: el servidor aún no ha cambiado el turno, pero la ejecución nueva ya corre.
  const resuming = turn.status === 'suspended' && run.resumedFrom === turn.runId && (run.status === 'starting' || run.status === 'running');
  if (resuming) return <TurnProgress turn={turn} controller={controller} />;
  switch (turn.status) {
    case 'running':
      return <TurnProgress turn={turn} controller={controller} />;
    case 'suspended':
      return <TurnSuspension turn={turn} controller={controller} />;
    case 'failed':
      return (
        <p className="runs-turn__error" role="alert">
          {turn.errorType && <span className="runs-badge runs-badge--failed">{turn.errorType}</span>} {turn.error ?? 'El turno ha fallado.'}
        </p>
      );
    case 'cancelled':
      return <p className="muted">Turno cancelado.</p>;
    default:
      return <TurnAnswer output={turn.output} />;
  }
}
