import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ErrorBoundary } from './ErrorBoundary';

afterEach(() => vi.restoreAllMocks());

function Bomb({ explode }: { explode: boolean }) {
  if (explode) throw new Error('boom en el render');
  return <p>contenido sano</p>;
}

describe('ErrorBoundary', () => {
  it('muestra el mensaje, registra el error en consola y deja el resto de la app viva', () => {
    const log = vi.spyOn(console, 'error').mockImplementation(() => undefined);
    render(
      <div>
        <p>resto de la app</p>
        <ErrorBoundary label="Entorno">
          <Bomb explode />
        </ErrorBoundary>
      </div>,
    );
    expect(screen.getByText('resto de la app')).toBeInTheDocument();
    const alert = screen.getByRole('alert');
    expect(alert).toHaveTextContent('Entorno');
    expect(alert).toHaveTextContent('boom en el render');
    expect(screen.getByRole('button', { name: 'Reintentar' })).toBeInTheDocument();
    expect(log.mock.calls.some((c) => c.some((a) => typeof a === 'string' && a.includes('Entorno')))).toBe(true);
  });

  it('Reintentar vuelve a pintar a los hijos y llama a onRetry', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => undefined);
    const onRetry = vi.fn();
    function Harness() {
      const [explode, setExplode] = useState(true);
      return (
        <ErrorBoundary
          label="Entorno"
          onRetry={() => {
            onRetry();
            setExplode(false);
          }}
        >
          <Bomb explode={explode} />
        </ErrorBoundary>
      );
    }
    render(<Harness />);
    await userEvent.click(screen.getByRole('button', { name: 'Reintentar' }));
    expect(onRetry).toHaveBeenCalledTimes(1);
    expect(screen.getByText('contenido sano')).toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it('un fallo de carga del módulo (import dinámico) también se captura', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => undefined);
    const { lazy, Suspense } = await import('react');
    const Broken = lazy(() => Promise.reject(new SyntaxError("does not provide an export named 'classifyApiKey'")));
    render(
      <ErrorBoundary label="Entorno">
        <Suspense fallback={<p>cargando</p>}>
          <Broken />
        </Suspense>
      </ErrorBoundary>,
    );
    expect(await screen.findByRole('alert')).toHaveTextContent("does not provide an export named 'classifyApiKey'");
  });
});
