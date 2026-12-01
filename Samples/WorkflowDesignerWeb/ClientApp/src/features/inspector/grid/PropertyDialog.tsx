// Diálogo de una propiedad compleja (tools, código, prompts, listas, mapas, JSON): el editor de siempre (`FIELD_COMPONENTS` o el que haya
// registrado la rejilla) sobre una copia del valor. Aceptar escribe una sola vez (un único paso de deshacer) en todos los objetos editados;
// Cancelar descarta. Con valores distintos entre objetos el editor parte vacío y solo escribe si se toca algo.
import { useId, useState, type ComponentType } from 'react';
import type { JsonValue } from '../../../api/types';
import { aggregateValues, changesFor, editorValue, type ValueChange } from '../../../domain/commonFields';
import type { FieldContext, FieldInputProps } from '../fields';
import type { FieldDescriptor } from '../schemaToFields';
import { EditDialog } from './EditDialog';

export interface PropertyDialogProps {
  descriptor: FieldDescriptor;
  values: (JsonValue | undefined)[];
  editor: ComponentType<FieldInputProps>;
  context: FieldContext;
  onCommit: (changes: ValueChange[]) => void;
  onClose: () => void;
}

export function PropertyDialog({ descriptor, values, editor: Editor, context, onCommit, onClose }: PropertyDialogProps) {
  const id = useId();
  const aggregate = aggregateValues(values);
  const mixed = aggregate.state === 'mixed';
  const [draft, setDraft] = useState<JsonValue | undefined>(() => editorValue(aggregate));
  const [touched, setTouched] = useState(false);

  const accept = () => {
    // Sin tocar nada no se escribe (con valores distintos, aceptar a ciegas los igualaría).
    if (touched) {
      const changes = changesFor(values, draft);
      if (changes.length > 0) onCommit(changes);
    }
    onClose();
  };

  return (
    <EditDialog title={descriptor.name} onAccept={accept} onCancel={onClose}>
      {descriptor.description && <p className="pgrid-dialog__hint">{descriptor.description}</p>}
      {mixed && (
        <p className="pgrid-dialog__hint inspector-warning" role="note">
          El valor difiere entre los {values.length} elementos seleccionados. Al aceptar, lo que escribas aquí se escribe en todos.
        </p>
      )}
      {descriptor.literal && <p className="pgrid-dialog__hint">Valor literal: no admite plantillas ({'{{ }}'}); se usa tal cual.</p>}
      <Editor
        descriptor={descriptor}
        value={draft}
        onChange={(next) => {
          setDraft(next);
          setTouched(true);
        }}
        control={{ id: `${id}-editor` }}
        context={context}
      />
    </EditDialog>
  );
}
