// Vista compacta del código de un step de código en el Inspector: las primeras líneas en solo lectura y el botón «Editar código…», que abre el
// mismo diálogo que la fila «…» de la rejilla y que el de los hooks (StepCodeDialog). El código sigue siendo una propiedad del step: Aceptar
// la escribe con el mismo `onChange` que usa la rejilla (un solo paso de deshacer por edición aceptada).
import { useState } from 'react';
import { Button } from '../../shared/ui';
import type { FieldContext } from './fields';
import { STEP_CODE_PROPERTY, StepCodeDialog, type StepCodeType } from './StepCodeDialog';

const PREVIEW_LINES = 6;

export interface StepCodeSectionProps {
  stepId: string;
  stepType: StepCodeType;
  code: string;
  required: boolean;
  context: FieldContext;
  onChange: (value: string | undefined) => void;
}

export function StepCodeSection({ stepId, stepType, code, required, context, onChange }: StepCodeSectionProps) {
  const [open, setOpen] = useState(false);
  const lines = code.replace(/\r\n/g, '\n').split('\n');
  const shown = lines.slice(0, PREVIEW_LINES).join('\n');
  const rest = lines.length - PREVIEW_LINES;
  return (
    <section aria-label="Código del step" className="inspector-code">
      <div className="inspector-code__bar">
        <span className="inspector-language__label">Código</span>
        <Button size="sm" variant="primary" onClick={() => setOpen(true)} title="Abre el editor con ayuda, autocompletado y «Comprobar» (también «…» en la fila del código)">
          Editar código…
        </Button>
      </div>
      <pre className="inspector-code__preview inspector-mono" aria-label="Vista previa del código" tabIndex={0}>
        {code === '' ? <span className="muted">(sin código)</span> : shown}
        {rest > 0 && <span className="muted">{`\n… ${rest} ${rest === 1 ? 'línea más' : 'líneas más'}`}</span>}
      </pre>
      {open && (
        <StepCodeDialog
          stepId={stepId}
          stepType={stepType}
          fieldName={STEP_CODE_PROPERTY[stepType]}
          required={required}
          value={code}
          context={context}
          onAccept={onChange}
          onClose={() => setOpen(false)}
        />
      )}
    </section>
  );
}
