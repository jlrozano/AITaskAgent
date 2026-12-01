// Bloque «Esperando información»: lo que pide el SuspendStep de la ejecución actual y el editor de la respuesta.
import { useRun } from '../../state';
import { ResponseEditor } from './ResponseEditor';
import { formatReviewData } from './suspension';
import { useResumeAction } from './useResumeAction';

export function SuspensionPanel() {
  const { status, suspension, runId } = useRun();
  const action = useResumeAction();
  if (status !== 'suspended' || !suspension || !runId) return null;
  const review = formatReviewData(suspension.dataToReview);
  return (
    <section className="runs-suspension" aria-label="Esperando información">
      <h3 className="runs-suspension__title">Esperando información</h3>
      <p className="runs-suspension__step">
        Suspendida en <code>{suspension.stepId}</code>
        {suspension.marker && suspension.marker !== suspension.stepId ? (
          <>
            {' '}
            (marcador <code>{suspension.marker}</code>)
          </>
        ) : null}
      </p>
      {suspension.rejectionReason && (
        <p className="runs-suspension__rejection" role="alert">
          Respuesta rechazada: {suspension.rejectionReason} Vuelve a responder.
        </p>
      )}
      <p className="runs-suspension__message">{suspension.message}</p>
      {review !== null && (
        <>
          <h4 className="runs-suspension__sub">Datos a revisar</h4>
          <pre className="runs-suspension__data" aria-label="Datos a revisar">
            {review}
          </pre>
        </>
      )}
      <ResponseEditor label="Respuesta" runId={runId} action={action} />
    </section>
  );
}
