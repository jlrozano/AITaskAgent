// Diálogo del código de un step de código (ScriptStep: JavaScript; CSharpStep: C#): el mismo que el de los hooks y validadores (marco, tamaño,
// ayuda acoplada con «Ayuda» y F1, «Comprobar» con comprobación automática y marcas, aviso de bloqueo y teclado del editor), que se
// comparten desde HookCodeParts.tsx. A diferencia de un hook, el código no vive en un fichero del paquete sino en la propiedad del step:
// el diálogo trabaja sobre una copia y Aceptar escribe una sola vez (un único paso de deshacer); Cancelar la descarta. Nada se guarda en el
// paquete hasta que el usuario guarda el workflow.
//   Ayuda: tema `step.ScriptStep` o `step.CSharpStep` del servidor (`GET /help/{topic}`).
//   Comprobar: `POST /packages/{id}/code/check-step` (propuesta, StepCodeCheckRequest); si el servidor no lo tiene, se dice y se esconde el botón.
//   Marcas: las de «Comprobar» y, mientras el texto no cambie, las del último «Validar» del workflow (`context.code.diagnostics`).
//   Bloqueo: el C# de un paquete que no es de confianza y un paquete abierto en solo lectura no se editan (se ven). Sin paquete abierto se
//   edita en el documento (no hay dónde comprobar).
import { useRef, useState } from 'react';
import { aggregateValues, changesFor, editorValue } from '../../domain/commonFields';
import { CodeEditor, toCodeLanguage, type CodeDiagnostic } from '../../shared/code';
import { usePackages } from '../../state';
import { isTrusted } from '../../state/packagesReducer';
import { useStepCodeCompletions } from './fields/CodeField';
import type { FieldContext } from './fields';
import { EditDialog } from './grid/EditDialog';
import { PropertyDialog, type PropertyDialogProps } from './grid/PropertyDialog';
import { CodeCheckPanel, CodeDialogLayout, CodeLockNotice, codeLockOf, editorMarkers, useCodeCheck, useDockedHelp, useReveal } from './HookCodeParts';
import './hookCode.css';

export type StepCodeType = 'ScriptStep' | 'CSharpStep';

/** La propiedad que guarda el código de cada tipo. */
export const STEP_CODE_PROPERTY: Record<StepCodeType, string> = { ScriptStep: 'script', CSharpStep: 'code' };

export const stepHelpTopic = (type: StepCodeType) => `step.${type}`;

const EDITOR_ROWS = 22;

export interface StepCodeDialogProps {
  stepId: string;
  stepType: StepCodeType;
  /** Nombre de la propiedad (nombra el editor para los lectores de pantalla). */
  fieldName: string;
  /** Una propiedad obligatoria no se quita al vaciarla. */
  required?: boolean;
  /** Código actual del step. */
  value: string;
  context: FieldContext;
  /** Aceptar con cambios: el texto nuevo (undefined = quitar la propiedad). No se llama si no se cambió nada. */
  onAccept: (value: string | undefined) => void;
  onClose: () => void;
}

export function StepCodeDialog({ stepId, stepType, fieldName, required = false, value, context, onAccept, onClose }: StepCodeDialogProps) {
  const language = stepType === 'ScriptStep' ? 'javascript' : 'csharp';
  const { current, ensureTrusted } = usePackages();
  const help = useDockedHelp(stepHelpTopic(stepType));
  const [text, setText] = useState(value);
  const areaBox = useRef<HTMLDivElement | null>(null);
  const reveal = useReveal(areaBox);
  const completions = useStepCodeCompletions(toCodeLanguage(language), context);

  const packageId = current?.id ?? null;
  const lock = current ? codeLockOf(current, language, isTrusted(current)) : null;
  const canEdit = lock === null;
  const dirty = text !== value;
  const check = useCodeCheck(packageId, packageId ? { language, stepType, stepId } : null, text);
  // Las marcas del último «Validar» solo valen para el texto sobre el que se hicieron.
  const savedMarkers: CodeDiagnostic[] = !dirty ? (context.code?.diagnostics ?? []) : [];

  const accept = () => {
    if (dirty) onAccept(text === '' && !required ? undefined : text);
    onClose();
  };

  return (
    <EditDialog
      title={`Código de «${stepId}» (${language === 'javascript' ? 'JavaScript' : 'C#'})`}
      className="hook-dialog"
      onCancel={onClose}
      onAccept={accept}
      footerStart={help.button}
    >
      <CodeDialogLayout
        help={help}
        top={
          <>
            <CodeLockNotice lock={lock} where={<code>{fieldName}</code>} {...(language === 'csharp' ? { onTrust: () => void ensureTrusted() } : {})} />
            <p className="pgrid-dialog__hint">
              {language === 'javascript' ? (
                <>
                  Cuerpo de la función del <code>ScriptStep</code>: ve <code>input</code>, <code>context</code>, <code>progress</code> y las librerías de <code>uses</code>; lo que devuelve con{' '}
                  <code>return</code> es el resultado. Corre en un proceso aislado.
                </>
              ) : (
                <>
                  Cuerpo del método del <code>CSharpStep</code>: recibe <code>call</code> y devuelve <code>call.Ok(valor)</code>. Se compila con el C# del paquete y corre en el proceso del
                  backend.
                </>
              )}
            </p>
          </>
        }
      >
        <div ref={areaBox} className="hook-code__editor">
          <CodeEditor
            aria-label={fieldName}
            language={language}
            rows={EDITOR_ROWS}
            value={text}
            disabled={!canEdit}
            onChange={setText}
            completions={completions}
            diagnostics={editorMarkers(check.markers, savedMarkers, check.state.status === 'done' && !check.stale)}
          />
          {dirty && canEdit && <p className="muted">Cambios sin aceptar.</p>}
        </div>
        <CodeCheckPanel check={check} onReveal={(line, column) => reveal(line, column)} disabledReason={packageId ? null : 'Abre un paquete para comprobar el código sin guardarlo.'} />
      </CodeDialogLayout>
    </EditDialog>
  );
}

/**
 * El diálogo de la propiedad de código en la rejilla (`PropertyGrid dialogs`): con UN step de código y un valor uniforme, el diálogo de código;
 * con varios steps o valores distintos, el genérico de siempre.
 */
export function StepCodeGridDialog(props: PropertyDialogProps) {
  const { descriptor, values, context, onCommit, onClose } = props;
  const step = context.code?.step;
  const aggregate = aggregateValues(values);
  if (!step || values.length !== 1 || aggregate.state === 'mixed' || descriptor.name !== STEP_CODE_PROPERTY[step.type]) return <PropertyDialog {...props} />;
  const current = editorValue(aggregate);
  return (
    <StepCodeDialog
      stepId={step.id}
      stepType={step.type}
      fieldName={descriptor.name}
      required={descriptor.required}
      value={typeof current === 'string' ? current : ''}
      context={context}
      onAccept={(next) => {
        const changes = changesFor(values, next);
        if (changes.length > 0) onCommit(changes);
      }}
      onClose={onClose}
    />
  );
}
