// Cabecera de la multiselección: cuántos steps se editan y cuáles son (id y tipo). Renombrar, borrar y la estructura solo con un step.
import type { StepNodeDto } from '../../api/types';
import { IMPLICIT_GROUP_TAG } from '../../domain';

export function MultiHeader({ steps }: { steps: StepNodeDto[] }) {
  return (
    <header className="inspector-header">
      <h3 className="inspector-header__title">{steps.length} steps seleccionados</h3>
      <ul className="inspector-multi" aria-label="Steps seleccionados">
        {steps.map((s) => (
          <li key={s.id}>
            <code>{s.id}</code> <span className="muted">{s.type ?? `${IMPLICIT_GROUP_TAG} (implícito)`}</span>
          </li>
        ))}
      </ul>
      <p className="muted">Se editan las propiedades y los hooks que comparten; cada cambio se escribe en todos.</p>
    </header>
  );
}
