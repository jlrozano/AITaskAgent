// Combobox filtrable con teclado y su filtro puro: listas largas de modelos (OpenRouter tiene cientos).
import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { Combobox } from './Combobox';
import { filterOptions, type ComboboxOption } from './comboboxFilter';

const many: ComboboxOption[] = Array.from({ length: 300 }, (_, i) => ({ value: `vendor-${String(i).padStart(3, '0')}/model-${i}` }));
const some: ComboboxOption[] = [{ value: 'openai/gpt-oss-20b' }, { value: 'z-ai/glm-5.2:free' }, { value: 'meta-llama/llama-3.3-70b:free' }, { value: 'Mistral/Small-3.2' }];

describe('filterOptions', () => {
  it('sin consulta devuelve las primeras `limit` y el total', () => {
    const { items, total } = filterOptions(many, '', 100);
    expect(items).toHaveLength(100);
    expect(total).toBe(300);
    expect(items[0]?.value).toBe('vendor-000/model-0');
  });

  it('filtra sin distinguir mayúsculas ni tildes, con todas las palabras en cualquier orden', () => {
    expect(filterOptions(some, 'FREE').items.map((o) => o.value)).toEqual(['z-ai/glm-5.2:free', 'meta-llama/llama-3.3-70b:free']);
    expect(filterOptions(some, 'free glm').items.map((o) => o.value)).toEqual(['z-ai/glm-5.2:free']);
    expect(filterOptions([{ value: 'ñandú' }], 'nandu').items).toHaveLength(1);
    expect(filterOptions(some, 'nope').total).toBe(0);
  });

  it('busca también en la etiqueta y pone primero lo que empieza por la consulta', () => {
    const options: ComboboxOption[] = [{ value: 'b-gpt' }, { value: 'gpt-4' }, { value: 'x', label: 'Mi GPT personal' }];
    expect(filterOptions(options, 'gpt').items.map((o) => o.value)).toEqual(['gpt-4', 'b-gpt', 'x']);
  });

  it('con 300 opciones y un tope, `total` cuenta todas las coincidencias', () => {
    const result = filterOptions(many, 'model-1', 5);
    expect(result.items).toHaveLength(5);
    expect(result.total).toBe(111);
  });
});

function Harness({ options, initial = '', onPick }: { options: ComboboxOption[]; initial?: string; onPick?: (v: string) => void }) {
  const [value, setValue] = useState(initial);
  return (
    <label>
      Modelo
      <Combobox
        options={options}
        value={value}
        onChange={(v) => {
          setValue(v);
          onPick?.(v);
        }}
      />
    </label>
  );
}

describe('Combobox', () => {
  it('muestra el valor actual aunque no esté en la lista', () => {
    render(<Harness options={some} initial="otro/modelo" />);
    expect(screen.getByRole('combobox', { name: 'Modelo' })).toHaveValue('otro/modelo');
  });

  it('con 300 opciones dibuja un máximo y avisa de las que faltan; filtrar las encuentra', async () => {
    const user = userEvent.setup();
    render(<Harness options={many} />);
    await user.click(screen.getByRole('combobox', { name: 'Modelo' }));
    expect(screen.getAllByRole('option')).toHaveLength(100);
    expect(screen.getByText('200 más: sigue escribiendo para filtrar.')).toBeInTheDocument();
    await user.type(screen.getByRole('combobox', { name: 'Modelo' }), 'vendor-299');
    expect(screen.getAllByRole('option').map((o) => o.textContent)).toEqual(['vendor-299/model-299']);
  });

  it('se maneja con teclado: flechas, Intro elige, Esc cierra sin cambiar', async () => {
    const user = userEvent.setup();
    const onPick = vi.fn();
    render(<Harness options={some} initial="openai/gpt-oss-20b" onPick={onPick} />);
    const input = screen.getByRole('combobox', { name: 'Modelo' });
    expect(input).toHaveAttribute('aria-expanded', 'false');

    await user.click(input);
    expect(input).toHaveAttribute('aria-expanded', 'true');
    // La opción actual es la activa al abrir.
    expect(input).toHaveAttribute('aria-activedescendant', screen.getByRole('option', { name: 'openai/gpt-oss-20b' }).id);

    await user.keyboard('{ArrowDown}{ArrowDown}');
    expect(input).toHaveAttribute('aria-activedescendant', screen.getByRole('option', { name: 'meta-llama/llama-3.3-70b:free' }).id);
    await user.keyboard('{Home}');
    expect(input).toHaveAttribute('aria-activedescendant', screen.getByRole('option', { name: 'openai/gpt-oss-20b' }).id);
    await user.keyboard('{End}');
    expect(input).toHaveAttribute('aria-activedescendant', screen.getByRole('option', { name: 'Mistral/Small-3.2' }).id);
    await user.keyboard('{ArrowUp}{Enter}');
    expect(onPick).toHaveBeenLastCalledWith('meta-llama/llama-3.3-70b:free');
    expect(input).toHaveValue('meta-llama/llama-3.3-70b:free');
    expect(screen.queryByRole('listbox')).not.toBeInTheDocument();

    onPick.mockClear();
    await user.keyboard('{ArrowDown}');
    expect(screen.getByRole('listbox')).toBeInTheDocument();
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('listbox')).not.toBeInTheDocument();
    expect(onPick).not.toHaveBeenCalled();
    expect(input).toHaveValue('meta-llama/llama-3.3-70b:free');
  });

  it('escribir filtra, Intro elige la primera coincidencia y solo se puede elegir de la lista', async () => {
    const user = userEvent.setup();
    const onPick = vi.fn();
    render(<Harness options={some} initial="openai/gpt-oss-20b" onPick={onPick} />);
    const input = screen.getByRole('combobox', { name: 'Modelo' });
    await user.click(input);
    await user.clear(input);
    await user.type(input, 'free');
    expect(within(screen.getByRole('listbox')).getAllByRole('option')).toHaveLength(2);
    await user.keyboard('{Enter}');
    expect(onPick).toHaveBeenCalledExactlyOnceWith('z-ai/glm-5.2:free');

    // Texto que no coincide con nada: no hay valor que elegir y al salir se vuelve al que había.
    onPick.mockClear();
    await user.click(input);
    await user.clear(input);
    await user.type(input, 'inventado');
    expect(screen.getByText('Ninguna coincidencia.')).toBeInTheDocument();
    await user.keyboard('{Enter}');
    expect(onPick).not.toHaveBeenCalled();
    await user.tab();
    expect(input).toHaveValue('z-ai/glm-5.2:free');
  });

  it('un clic en una opción la elige', async () => {
    const user = userEvent.setup();
    const onPick = vi.fn();
    render(<Harness options={some} onPick={onPick} />);
    await user.click(screen.getByRole('combobox', { name: 'Modelo' }));
    await user.click(screen.getByRole('option', { name: 'Mistral/Small-3.2' }));
    expect(onPick).toHaveBeenCalledExactlyOnceWith('Mistral/Small-3.2');
    expect(screen.getByRole('combobox', { name: 'Modelo' })).toHaveValue('Mistral/Small-3.2');
  });
});
