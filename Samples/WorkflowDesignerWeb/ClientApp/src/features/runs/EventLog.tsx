// Registro de eventos: filtros por nivel, step y texto; lista con ventana (miles de eventos), autoscroll con pausa
// y detalle del evento seleccionado.
import type { RunEventDto } from '../../api/types';
import { copyText } from '../../shared/clipboard';
import { Button, useToast } from '../../shared/ui';
import { EVENT_LEVELS, eventLevel, eventMessage } from './eventFilter';
import { LOG_ROW_HEIGHT, useEventLogView } from './useEventLogView';

const LEVEL_LABEL = { info: 'Info', warning: 'Aviso', error: 'Error' } as const;

function time(ts: string): string {
  const date = new Date(ts);
  return Number.isNaN(date.getTime()) ? ts : date.toISOString().slice(11, 23);
}

function detailJson(event: RunEventDto): string {
  return JSON.stringify(event, null, 2);
}

export function EventLog({ events, onSelectStep }: { events: readonly RunEventDto[]; onSelectStep: (stepId: string) => void }) {
  const view = useEventLogView(events);
  const { show } = useToast();
  const { filter, range, visible, selected } = view;

  return (
    <div className="runs-log">
      <div className="runs-log__filters" role="group" aria-label="Filtros del registro">
        {EVENT_LEVELS.map((level) => (
          <label key={level} className="runs-log__check">
            <input type="checkbox" checked={filter.levels.has(level)} onChange={() => view.toggleLevel(level)} /> {LEVEL_LABEL[level]}
          </label>
        ))}
        <label>
          <span className="visually-hidden">Filtrar por step</span>
          <select aria-label="Filtrar por step" value={filter.stepId} onChange={(e) => view.setStepFilter(e.target.value)}>
            <option value="">Todos los steps</option>
            {view.stepIds.map((id) => (
              <option key={id} value={id}>
                {id}
              </option>
            ))}
          </select>
        </label>
        <input
          type="search"
          aria-label="Buscar en el registro"
          placeholder="Buscar…"
          value={filter.text}
          onChange={(e) => view.setTextFilter(e.target.value)}
        />
        <span className="muted" aria-live="off">
          {view.filtered.length === events.length ? `${events.length} eventos` : `${view.filtered.length} de ${events.length}`}
        </span>
        {!view.follow && (
          <Button size="sm" onClick={view.resumeFollow}>
            Ir al final
          </Button>
        )}
      </div>
      <div ref={view.container} className="runs-log__scroll" role="log" aria-label="Eventos de la ejecución" aria-live="off" tabIndex={0} onScroll={view.onScroll}>
        <div style={{ height: range.totalHeight, position: 'relative' }}>
          <ul className="runs-log__rows" style={{ transform: `translateY(${range.offsetTop}px)` }}>
            {visible.map((event) => {
              const level = eventLevel(event);
              const open = selected?.seq === event.seq;
              return (
                <li key={event.seq} style={{ height: LOG_ROW_HEIGHT }}>
                  <button
                    type="button"
                    className={`runs-log__row runs-log__row--${level}`}
                    aria-expanded={open}
                    aria-controls="runs-event-detail"
                    onClick={() => {
                      view.select(event.seq);
                      if (event.stepId) onSelectStep(event.stepId);
                    }}
                  >
                    <span className="runs-log__seq">#{event.seq}</span>
                    <span className="runs-log__time">{time(event.ts)}</span>
                    <span className="runs-log__type">{event.type}</span>
                    <span className="runs-log__step">{event.stepId ?? ''}</span>
                    <span className="runs-log__msg">{eventMessage(event)}</span>
                  </button>
                </li>
              );
            })}
          </ul>
        </div>
      </div>
      {selected && (
        <section id="runs-event-detail" className="runs-log__detail" aria-label={`Detalle del evento ${selected.seq}`}>
          <div className="runs-result__bar">
            <strong>
              Evento #{selected.seq} · {selected.type}
            </strong>
            <Button size="sm" onClick={async () => show((await copyText(detailJson(selected))) ? 'Copiado al portapapeles.' : 'No se pudo copiar.')}>
              Copiar JSON
            </Button>
          </div>
          <pre>{detailJson(selected)}</pre>
        </section>
      )}
    </div>
  );
}
