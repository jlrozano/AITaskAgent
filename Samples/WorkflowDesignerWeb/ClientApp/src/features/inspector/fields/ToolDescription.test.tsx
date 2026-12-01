import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { ToolDescription, shortDescription } from './ToolsField';

describe('shortDescription', () => {
  it('se queda con la primera línea o frase', () => {
    expect(shortDescription('Lee un fichero.')).toEqual({ short: 'Lee un fichero.', truncated: false });
    expect(shortDescription('Lee un fichero. Admite rutas relativas.')).toEqual({ short: 'Lee un fichero.', truncated: true });
    expect(shortDescription('Primera línea\nSegunda línea')).toEqual({ short: 'Primera línea', truncated: true });
  });

  it('acorta una frase larga con puntos suspensivos', () => {
    const { short, truncated } = shortDescription('x'.repeat(300));
    expect(truncated).toBe(true);
    expect(short.length).toBeLessThan(120);
    expect(short.endsWith('…')).toBe(true);
  });
});

describe('ToolDescription', () => {
  it('muestra la primera frase con «más», que despliega todo y vuelve a plegar', async () => {
    const user = userEvent.setup();
    render(<ToolDescription text={'Busca en la web.\nDevuelve hasta diez resultados con título y URL.'} />);
    expect(screen.getByText(/Busca en la web\./)).not.toHaveTextContent('diez resultados');
    const more = screen.getByRole('button', { name: 'más' });
    expect(more).toHaveAttribute('aria-expanded', 'false');
    await user.click(more);
    expect(screen.getByText(/diez resultados/)).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'menos' }));
    expect(screen.queryByText(/diez resultados/)).not.toBeInTheDocument();
  });

  it('una descripción corta no lleva «más»', () => {
    render(<ToolDescription text="Lista una carpeta." />);
    expect(screen.queryByRole('button')).not.toBeInTheDocument();
  });
});
