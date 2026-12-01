// Respuesta final de un turno: texto con saltos de línea y bloques de código simples, o JSON formateado y plegable.
import type { JsonValue } from '../../../api/types';
import { splitAnswerBlocks } from './sessionModel';

const OPEN_LINES = 14;

export function TurnAnswer({ output }: { output: JsonValue | undefined }) {
  if (output === undefined) return <p className="muted">El turno terminó sin respuesta.</p>;
  if (typeof output === 'string') {
    return (
      <div className="runs-answer">
        {splitAnswerBlocks(output).map((block, index) =>
          block.kind === 'code' ? (
            <pre key={index} className="runs-answer__code" aria-label={block.lang ? `Código ${block.lang}` : 'Código'}>
              <code>{block.text}</code>
            </pre>
          ) : (
            <p key={index} className="runs-answer__text">
              {block.text}
            </p>
          ),
        )}
      </div>
    );
  }
  const text = JSON.stringify(output, null, 2);
  return (
    <details className="runs-answer runs-answer__json" open={text.split('\n').length <= OPEN_LINES}>
      <summary>Respuesta (JSON)</summary>
      <pre className="runs-answer__code">{text}</pre>
    </details>
  );
}
