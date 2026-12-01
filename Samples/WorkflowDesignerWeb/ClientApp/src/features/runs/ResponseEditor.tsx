// Editor de la respuesta a una suspensión (JSON o texto) con el botón «Reanudar».
import { useState } from 'react';
import { Button, Field } from '../../shared/ui';
import type { ResumeAction } from './useResumeAction';

export interface ResponseEditorProps {
  /** Nombre accesible (distingue varios editores en pantalla). */
  label: string;
  runId: string;
  action: ResumeAction;
  rows?: number;
  onResumed?: () => void;
}

export function ResponseEditor({ label, runId, action, rows = 3, onResumed }: ResponseEditorProps) {
  const [text, setText] = useState('');
  const send = async () => {
    if (await action.submit(runId, text)) onResumed?.();
  };
  return (
    <div className="runs-response">
      <Field label={label} error={action.error} hint="Se envía como JSON si lo es ({ &quot;approved&quot;: true }); si no, como texto.">
        {(control) => (
          <textarea
            {...control}
            className="mono runs-input__text"
            rows={rows}
            spellCheck={false}
            value={text}
            onChange={(e) => {
              setText(e.target.value);
              if (action.error) action.clearError();
            }}
          />
        )}
      </Field>
      <Button variant="primary" size="sm" busy={action.busy} onClick={() => void send()}>
        Reanudar
      </Button>
    </div>
  );
}
