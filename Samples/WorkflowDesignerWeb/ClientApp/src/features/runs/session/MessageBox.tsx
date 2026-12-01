// Cuadro de mensaje al pie del transcript. Con un schema de una sola propiedad de texto obligatoria, un textarea
// (Intro envía, Mayús+Intro salta de línea, sin enviar durante una composición IME); en otro caso, el editor JSON con el
// ejemplo del schema y su validación local. Deshabilitado mientras haya un turno en curso o suspendido.
import { useEffect, useRef, useState, type KeyboardEvent } from 'react';
import { Button, Field } from '../../../shared/ui';
import { SchemaHint } from '../SchemaHint';
import type { RunController } from '../useRunController';
import type { SessionController } from './useSessionController';

export interface MessageBoxProps {
  controller: SessionController;
  runInput: RunController['runInput'];
  textProperty: string | null;
  /** Al enviar, el foco pasa al transcript (el cuadro queda deshabilitado hasta que el turno termine). */
  onSent: () => void;
}

export function MessageBox({ controller, runInput, textProperty, onSent }: MessageBoxProps) {
  const { busy, packageId, dirty, error } = controller;
  const [text, setText] = useState('');
  const field = useRef<HTMLTextAreaElement>(null);
  const wasBusy = useRef(false);
  const disabled = busy || !packageId;
  const jsonReady = runInput.parsed.ok && runInput.schemaIssues.length === 0;
  const canSend = !disabled && (textProperty ? text.trim() !== '' : jsonReady);

  // El turno termina: el foco vuelve al cuadro si nadie lo ha movido a otro control.
  useEffect(() => {
    const active = document.activeElement;
    if (wasBusy.current && !busy && (active === document.body || active === null || active?.classList.contains('runs-transcript'))) field.current?.focus();
    wasBusy.current = busy;
  }, [busy]);

  const submit = async () => {
    if (!canSend) return;
    const input = textProperty ? { [textProperty]: text.trim() } : runInput.parsed.ok ? runInput.parsed.value : null;
    onSent();
    if (await controller.send(input) && textProperty) setText('');
  };

  const onKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    const composing = event.nativeEvent.isComposing || event.keyCode === 229;
    const wantsSend = textProperty ? event.key === 'Enter' && !event.shiftKey : event.key === 'Enter' && (event.ctrlKey || event.metaKey);
    if (!wantsSend || composing) return;
    event.preventDefault();
    void submit();
  };

  return (
    <div className="runs-composer">
      {!packageId && <p className="muted runs-composer__note">Abre un paquete para iniciar una sesión.</p>}
      {dirty && <p className="muted runs-composer__note">Los turnos usan el paquete guardado: el lienzo sin enviar, los borradores de la configuración o un guardado pendiente (conflicto, error) no se aplican hasta guardar el paquete.</p>}
      {error && (
        <p className="runs-composer__error" role="alert">
          {error}
        </p>
      )}
      {textProperty ? (
        <Field label={`Mensaje (${textProperty})`} hint="Intro envía, Mayús+Intro añade una línea.">
          {(control) => (
            <textarea
              {...control}
              ref={field}
              className="runs-composer__text"
              rows={2}
              disabled={disabled}
              placeholder={packageId ? 'Escribe un mensaje…' : 'Abre un paquete para iniciar una sesión'}
              value={text}
              onChange={(e) => setText(e.target.value)}
              onKeyDown={onKeyDown}
            />
          )}
        </Field>
      ) : (
        <>
          <Field label="Mensaje (JSON)" error={runInput.parsed.ok ? null : runInput.parsed.message} hint="Ctrl+Intro envía.">
            {(control) => (
              <textarea
                {...control}
                ref={field}
                className="mono runs-composer__text"
                rows={3}
                spellCheck={false}
                disabled={disabled}
                value={runInput.input}
                onChange={(e) => runInput.changeInput(e.target.value)}
                onKeyDown={onKeyDown}
              />
            )}
          </Field>
          <SchemaHint controller={{ runInput }} />
        </>
      )}
      <Button variant="primary" size="sm" onClick={() => void submit()} disabled={!canSend} busy={controller.sending}>
        Enviar
      </Button>
    </div>
  );
}
