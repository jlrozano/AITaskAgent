// Combobox con `allowCustom`: elegir de la lista o escribir un valor propio.
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { describe, expect, it } from 'vitest';
import { Combobox } from './Combobox';

const options = [{ value: 'haiku' }, { value: 'opus' }, { value: 'sonnet' }];

function Harness({ allowCustom, initial = 'sonnet' }: { allowCustom: boolean; initial?: string }) {
  const [value, setValue] = useState(initial);
  return <Combobox aria-label="Modelo" options={options} value={value} allowCustom={allowCustom} onChange={setValue} />;
}

describe('Combobox allowCustom', () => {
  it('ofrece «Usar «texto»» cuando lo escrito no es una opción y lo guarda al elegirlo', async () => {
    const user = userEvent.setup();
    render(<Harness allowCustom />);
    const input = screen.getByRole('combobox', { name: 'Modelo' });
    await user.click(input);
    await user.type(input, 'mi-modelo');
    expect(screen.getByRole('option', { name: 'Usar «mi-modelo»' })).toBeInTheDocument();
    await user.keyboard('{Enter}');
    expect(input).toHaveValue('mi-modelo');
  });

  it('no ofrece «Usar» si lo escrito ya es una opción, y la opción filtrada sigue siendo la primera', async () => {
    const user = userEvent.setup();
    render(<Harness allowCustom />);
    const input = screen.getByRole('combobox', { name: 'Modelo' });
    await user.click(input);
    await user.type(input, 'OPUS');
    expect(screen.queryByRole('option', { name: /Usar/ })).not.toBeInTheDocument();
    await user.keyboard('{Enter}');
    expect(input).toHaveValue('opus');
  });

  it('sin allowCustom solo se elige de la lista y un valor actual fuera de ella se sigue viendo', async () => {
    const user = userEvent.setup();
    render(<Harness allowCustom={false} initial="fuera" />);
    const input = screen.getByRole('combobox', { name: 'Modelo' });
    expect(input).toHaveValue('fuera');
    await user.click(input);
    await user.type(input, 'xyz');
    expect(screen.queryByRole('option', { name: /Usar/ })).not.toBeInTheDocument();
    await user.keyboard('{Enter}');
    expect(input).toHaveValue('fuera');
  });
});
