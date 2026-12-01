// El resultado de una ejecución fallida muestra el tipo del error junto al mensaje; la tabla de steps, el de cada step.
import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { ToastProvider } from '../../shared/ui';
import { ResultViewer } from './ResultViewer';
import { StepTable } from './StepTable';
import type { RunController } from './useRunController';

const controller = (patch: Partial<RunController>) => ({ run: { status: 'failed' }, result: null, errorText: null, errorType: null, ...patch }) as unknown as RunController;

describe('ResultViewer: tipo de error', () => {
  it('muestra el tipo junto al mensaje', () => {
    render(
      <ToastProvider>
        <ResultViewer controller={controller({ errorText: 'Step outliner exceeded its limit of 60 s', errorType: 'Timeout' })} />
      </ToastProvider>,
    );
    expect(screen.getByLabelText('Tipo de error: Timeout')).toHaveTextContent('Timeout');
    expect(screen.getByLabelText('Error de la ejecución')).toHaveTextContent('Step outliner exceeded its limit of 60 s');
  });

  it('sin tipo (servidor antiguo) solo hay mensaje', () => {
    render(
      <ToastProvider>
        <ResultViewer controller={controller({ errorText: 'boom' })} />
      </ToastProvider>,
    );
    expect(screen.queryByLabelText(/Tipo de error/)).not.toBeInTheDocument();
    expect(screen.getByLabelText('Error de la ejecución')).toHaveTextContent('boom');
  });

  it('un resultado correcto no lleva tipo', () => {
    render(
      <ToastProvider>
        <ResultViewer controller={controller({ run: { status: 'completed' } as never, result: { result: { ok: 1 }, error: undefined } })} />
      </ToastProvider>,
    );
    expect(screen.queryByLabelText(/Tipo de error/)).not.toBeInTheDocument();
  });
});

describe('ResultViewer: ExecStep', () => {
  const message = [
    "ExecStep 'build': the process exited with code 3 (expected one of: 0).",
    'Last 2000 characters of stderr:',
    'error: cannot open dist/app.js',
  ].join('\n');

  it('muestra el código de salida y el final de stderr tal como vienen en el mensaje', () => {
    render(
      <ToastProvider>
        <ResultViewer controller={controller({ errorText: message, errorType: 'Exception:ExecStepException' })} />
      </ToastProvider>,
    );
    expect(screen.getByLabelText('Tipo de error: Exception:ExecStepException')).toBeInTheDocument();
    const body = screen.getByLabelText('Error de la ejecución');
    expect(body.textContent).toBe(message);
    expect(body).toHaveTextContent('exited with code 3');
    expect(body).toHaveTextContent('error: cannot open dist/app.js');
  });
});

describe('StepTable: tipo de error', () => {
  it('pone el tipo en la fila del step que falló', () => {
    render(
      <StepTable
        rows={[{ stepId: 'outliner', state: 'failed', attempts: 1, error: 'Step outliner exceeded its limit of 60 s', errorType: 'Timeout' }]}
        selection={null}
        onSelect={() => undefined}
      />,
    );
    expect(screen.getByTitle('Tipo de error')).toHaveTextContent('Timeout');
    expect(screen.getByText(/exceeded its limit of 60 s/)).toBeInTheDocument();
  });
});
