// Contenedores del step: listas de hijos y, en los de tipo mapa, claves editables con alta y baja.
import { useState } from 'react';
import type { ContainerSpecDto, StepNodeDto } from '../../api/types';
import { isMapContainer, slotKeyError, type SlotRef } from '../../domain';
import { useWorkflow } from '../../state';
import { Button, Field } from '../../shared/ui';
import { ChildList } from './ChildList';
import { MapKeyRow } from './MapKeyRow';

function useChildActions() {
  const { inspectorActions: actions } = useWorkflow();
  return (slot: SlotRef, label: string, steps: StepNodeDto[]) => (
    <ChildList
      label={label}
      steps={steps}
      onSelect={actions.select}
      onMove={(id, index) => actions.moveStep(id, slot, index)}
      onRemove={actions.removeStep}
    />
  );
}

function AddKey({ keys, onAdd }: { keys: string[]; onAdd: (key: string) => void }) {
  const [draft, setDraft] = useState('');
  const error = draft === '' ? null : slotKeyError(keys, null, draft);
  const add = () => {
    if (draft.trim() === '' || error) return;
    onAdd(draft);
    setDraft('');
  };
  return (
    <div className="inspector-key">
      <Field label="Nueva clave" error={error} className="inspector-key__field">
        {(control) => (
          <input
            {...control}
            type="text"
            value={draft}
            onChange={(e) => setDraft(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === 'Enter') add();
            }}
          />
        )}
      </Field>
      <Button size="sm" disabled={draft.trim() === '' || error !== null} onClick={add}>
        Añadir clave
      </Button>
    </div>
  );
}

export function ContainersSection({ step, specs }: { step: StepNodeDto; specs: ContainerSpecDto[] }) {
  const { inspectorActions: actions } = useWorkflow();
  const children = useChildActions();
  // Contenedores del catálogo y, además, los que traiga el documento aunque el catálogo no los declare.
  const known = new Set(specs.map((s) => s.name));
  const all: ContainerSpecDto[] = [
    ...specs,
    ...Object.entries(step.containers ?? {})
      .filter(([name]) => !known.has(name))
      .map(([name, value]): ContainerSpecDto => ({ name, kind: isMapContainer(value) ? 'map' : 'list' })),
  ];
  if (all.length === 0) return null;

  return (
    <section className="inspector-containers" aria-label="Contenedores">
      <h4 className="inspector-subtitle">Contenedores</h4>
      {all.map((spec) => {
        const value = step.containers?.[spec.name];
        return (
          <div key={spec.name} className="inspector-container" data-container={spec.name}>
            <h5 className="inspector-container__name">{spec.name}</h5>
            {spec.description && <p className="ui-field__hint">{spec.description}</p>}
            {spec.kind === 'list' || (value !== undefined && !isMapContainer(value)) ? (
              children({ stepId: step.id, container: spec.name }, spec.name, (value as StepNodeDto[] | undefined) ?? [])
            ) : (
              <>
                {Object.entries((value as Record<string, StepNodeDto[]> | undefined) ?? {}).map(([key, steps]) => (
                  <div key={key} className="inspector-slot" role="group" aria-label={`${spec.name}: ${key}`}>
                    <MapKeyRow
                      keyName={key}
                      validate={(c) => slotKeyError(Object.keys(value as object), key, c)}
                      onRename={(to) => actions.renameSlot(step.id, spec.name, key, to)}
                      onRemove={() => actions.removeSlot(step.id, spec.name, key)}
                    />
                    {children({ stepId: step.id, container: spec.name, key }, `${spec.name}: ${key}`, steps)}
                  </div>
                ))}
                <AddKey
                  keys={Object.keys((value as object | undefined) ?? {})}
                  onAdd={(key) => actions.addSlot(step.id, spec.name, key)}
                />
              </>
            )}
          </div>
        );
      })}
    </section>
  );
}
