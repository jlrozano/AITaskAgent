// El registro de eventos enseña, con el step al que pertenecen, los `log` (niveles info/warning/error) y los `step.progress` de un step de
// código, y de estos el avance «actual/total» junto al mensaje.
import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import type { RunEventDto } from '../../api/types';
import { ToastProvider } from '../../shared/ui';
import { EventLog } from './EventLog';
import { eventMessage, filterEvents, ALL_LEVELS_FILTER } from './eventFilter';

const base = { runId: 'r', ts: '2026-01-01T00:00:00Z' };
const events: RunEventDto[] = [
  { ...base, seq: 1, type: 'step.started', stepId: 'calc' },
  { ...base, seq: 2, type: 'step.progress', stepId: 'calc', stepPath: 'calc', message: 'Procesando', data: { current: 40, total: 100 } },
  { ...base, seq: 3, type: 'step.progress', stepId: 'calc', message: 'Sin total', data: { current: 7 } },
  { ...base, seq: 4, type: 'step.progress', stepId: 'calc', message: 'Solo mensaje' },
  { ...base, seq: 5, type: 'log', stepId: 'calc', level: 'info', message: 'hola' },
  { ...base, seq: 6, type: 'log', stepId: 'calc', level: 'warning', message: 'ojo' },
  { ...base, seq: 7, type: 'log', stepId: 'calc', level: 'error', message: 'mal' },
];

describe('eventMessage', () => {
  it('añade «actual/total» a un step.progress y no toca el resto', () => {
    expect(eventMessage(events[1]!)).toBe('Procesando · 40/100');
    expect(eventMessage(events[2]!)).toBe('Sin total · 7');
    expect(eventMessage(events[3]!)).toBe('Solo mensaje');
    expect(eventMessage({ ...base, seq: 9, type: 'step.progress', data: { current: 1, total: 2 } })).toBe('1/2');
    expect(eventMessage(events[4]!)).toBe('hola');
    expect(eventMessage({ ...base, seq: 9, type: 'log', message: 'x', data: { current: 1 } })).toBe('x');
  });

  it('el filtro de texto encuentra el avance', () => {
    expect(filterEvents(events, { ...ALL_LEVELS_FILTER, text: '40/100' }).map((e) => e.seq)).toEqual([2]);
  });
});

describe('EventLog con eventos de un step de código', () => {
  it('cada fila lleva su step; el progreso enseña 40/100 y los log salen con su nivel', async () => {
    const user = userEvent.setup();
    render(
      <ToastProvider>
        <EventLog events={events} onSelectStep={() => undefined} />
      </ToastProvider>,
    );
    const log = screen.getByRole('log', { name: 'Eventos de la ejecución' });
    const rows = within(log).getAllByRole('button');
    expect(rows).toHaveLength(7);
    for (const row of rows) expect(row).toHaveTextContent('calc');
    expect(rows[1]).toHaveTextContent('step.progress');
    expect(rows[1]).toHaveTextContent('Procesando · 40/100');
    expect(rows[4]).toHaveClass('runs-log__row--info');
    expect(rows[5]).toHaveClass('runs-log__row--warning');
    expect(rows[6]).toHaveClass('runs-log__row--error');

    await user.click(rows[1]!);
    expect(screen.getByRole('region', { name: 'Detalle del evento 2' })).toHaveTextContent('"current": 40');
  });
});
