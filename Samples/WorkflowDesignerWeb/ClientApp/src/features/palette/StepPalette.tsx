// Paleta de steps (feature `palette`).
//
// CONTRATO (fijo; lo usa src/app/DesignerLayout.tsx):
//   <StepPalette />
//   - Sin props. Lee useCatalog() (steps agrupados por `category`, `description` como ayuda) y añade con
//     useWorkflow().actions.addStep(tag, hueco) al pulsar (clic o Intro): al contenedor seleccionado o al primer nivel.
//   - Arrastre al lienzo: setDraggedStepTag(event.dataTransfer, tag) de src/shared/dnd.ts; el lienzo decide dónde cae.
//   - Muestra loading/error del catálogo. Al final, la sección «Plantillas» de la biblioteca (mismo buscador): clic o arrastre
//     piden el diálogo de inserción con `useTemplateUi().requestInsert` (el diálogo lo monta la app).
import './palette.css';
import { useId, useMemo, useState } from 'react';
import { useCatalog } from '../../state';
import { PaletteItem } from './PaletteItem';
import { TemplateSection } from './TemplateSection';
import { groupSteps } from './paletteModel';
import { describeTarget, usePaletteAdd } from './usePaletteAdd';

export function StepPalette() {
  const { steps, loading, error } = useCatalog();
  const { target, add } = usePaletteAdd();
  const [query, setQuery] = useState('');
  const groups = useMemo(() => groupSteps(steps, query), [steps, query]);
  const searchId = useId();

  if (loading) return <p className="muted">Cargando catálogo…</p>;
  if (error) return <p role="alert">{error}</p>;
  return (
    <div className="palette">
      <label className="visually-hidden" htmlFor={searchId}>
        Buscar steps
      </label>
      <input
        id={searchId}
        type="search"
        className="palette__search"
        placeholder="Buscar…"
        value={query}
        onChange={(event) => setQuery(event.target.value)}
      />
      <p className="palette__target" aria-live="polite">
        Clic o Intro añade a <strong>{describeTarget(target)}</strong>; o arrástralo al lienzo.
      </p>
      {groups.length === 0 && <p className="muted">Ningún step coincide con «{query}».</p>}
      <ul className="palette__groups" aria-label="Tipos de step">
        {groups.map((group) => (
          <li key={group.category} className="palette-group">
            <h3 className="palette-group__title" id={`${searchId}-${group.category}`}>
              {group.label}
            </h3>
            <ul className="palette-group__list" aria-labelledby={`${searchId}-${group.category}`}>
              {group.steps.map((step) => (
                <PaletteItem key={step.tag} step={step} onAdd={add} />
              ))}
            </ul>
          </li>
        ))}
      </ul>
      <p className="palette__origin muted">
        <a href="#/installed">¿De dónde vienen estos pasos?</a> Plugins instalados.
      </p>
      <TemplateSection query={query} />
    </div>
  );
}
