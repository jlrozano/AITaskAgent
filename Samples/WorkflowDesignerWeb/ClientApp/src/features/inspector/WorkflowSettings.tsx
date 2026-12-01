// Ajustes del workflow (sin step seleccionado): nombre, lista ordenada del primer nivel (subir/bajar, mover a un contenedor) y
// resumen de errores.
import { allSteps } from '../../domain';
import { useWorkflow } from '../../state';
import { Field } from '../../shared/ui';
import { ChildList } from './ChildList';
import { NugetSection } from './NugetSection';
import { ScriptsSection } from './ScriptsSection';
import { SharedCSharpSection } from './SharedCSharpSection';

export function WorkflowSettings() {
  const { document, errors, inspectorActions: actions } = useWorkflow();
  const total = allSteps(document).length;
  return (
    <div className="inspector">
      <h3 className="inspector-header__title">Workflow</h3>
      <Field label="Nombre">
        {(control) => <input {...control} type="text" value={document.name} onChange={(e) => actions.setName(e.target.value)} />}
      </Field>
      <p>
        {total} {total === 1 ? 'step' : 'steps'} ({document.steps.length} de primer nivel).
      </p>
      <section aria-label="Orden del primer nivel">
        <h4 className="inspector-subtitle">Orden de ejecución</h4>
        <ChildList
          label="Primer nivel"
          steps={document.steps}
          onSelect={actions.select}
          onMove={(id, index) => actions.moveStep(id, null, index)}
          onRemove={actions.removeStep}
        />
      </section>
      <SharedCSharpSection />
      <ScriptsSection />
      <NugetSection />
      {errors.length === 0 ? (
        <p className="muted">Sin errores de validación.</p>
      ) : (
        <section aria-label="Errores del workflow">
          <h4 className="inspector-subtitle">
            {errors.length} {errors.length === 1 ? 'error' : 'errores'}
          </h4>
          <ul className="inspector-errors">
            {errors.map((e, i) => (
              <li key={`${i}-${e.message}`}>
                {e.stepId ? (
                  <button type="button" className="inspector-link" onClick={() => actions.select(e.stepId!)}>
                    {e.message}
                  </button>
                ) : (
                  e.message
                )}
              </li>
            ))}
          </ul>
        </section>
      )}
      <p className="muted">Selecciona un step para editarlo.</p>
    </div>
  );
}
