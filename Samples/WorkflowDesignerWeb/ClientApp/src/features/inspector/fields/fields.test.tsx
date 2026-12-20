// Edición de cada tipo de campo, aislada (sin documento): PropertyRow + un estado local que refleja el valor.
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { describe, expect, it } from 'vitest';
import type { JsonSchema, JsonValue } from '../../../api/types';
import { PropertyRow } from '../PropertyRow';
import { schemaToFields } from '../schemaToFields';
import { parseJsonText } from './JsonField';
import { numberError } from './NumberField';

function Harness({
  schema,
  name = 'p',
  tag,
  initial,
  required = false,
}: {
  schema: JsonSchema;
  name?: string;
  tag?: string;
  initial?: JsonValue;
  required?: boolean;
}) {
  const [value, setValue] = useState<JsonValue | undefined>(initial);
  const descriptor = schemaToFields({ type: 'object', properties: { [name]: schema }, required: required ? [name] : [] }, tag)[0]!;
  return (
    <>
      <PropertyRow
        descriptor={descriptor}
        value={value}
        onChange={setValue}
        context={{ profiles: ['Classifier', 'Writer'], prompts: ['classify', 'summarize'], tools: [] }}
      />
      <output data-testid="value">{value === undefined ? '<absent>' : JSON.stringify(value)}</output>
    </>
  );
}
const value = () => screen.getByTestId('value').textContent;

describe('campos', () => {
  it('String: edita y, al vaciar, deja la propiedad ausente', async () => {
    const user = userEvent.setup();
    render(<Harness schema={{ type: 'string', description: 'Una ayuda' }} />);
    expect(screen.getByText('Una ayuda')).toBeInTheDocument();
    await user.type(screen.getByLabelText('p'), 'hola');
    expect(value()).toBe('"hola"');
    await user.clear(screen.getByLabelText('p'));
    expect(value()).toBe('<absent>');
  });

  it('String obligatorio: marca required y conserva la cadena vacía', async () => {
    const user = userEvent.setup();
    render(<Harness schema={{ type: 'string' }} initial="x" required />);
    const input = screen.getByLabelText(/^p/);
    expect(input).toHaveAttribute('aria-required', 'true');
    await user.clear(input);
    expect(value()).toBe('""');
  });

  it('Multilínea por x-editor y por nombre', () => {
    const { unmount } = render(<Harness schema={{ type: 'string', 'x-editor': 'multiline' }} />);
    expect(screen.getByLabelText('p').tagName).toBe('TEXTAREA');
    unmount();
    render(<Harness schema={{ type: 'string' }} name="scriptBody" />);
    expect(screen.getByLabelText('scriptBody').tagName).toBe('TEXTAREA');
  });

  it('Number entero: valida entero y rango sin escribir valores inválidos', async () => {
    const user = userEvent.setup();
    render(<Harness schema={{ type: 'integer', minimum: 8, maximum: 128, default: 64 }} />);
    const input = screen.getByLabelText('p');
    expect(input).toHaveAttribute('placeholder', '64');
    await user.type(input, '200');
    // «2» y «20» eran válidos y se escribieron; «200» supera el máximo y ya no se escribe.
    expect(value()).toBe('20');
    expect(input).toHaveAttribute('aria-invalid', 'true');
    expect(screen.getByRole('alert')).toHaveTextContent('Máximo 128');
    await user.clear(input);
    expect(value()).toBe('<absent>');
    await user.type(input, '16');
    expect(value()).toBe('16');
    expect(input).not.toHaveAttribute('aria-invalid');
    await user.clear(input);
    await user.type(input, '1.5');
    expect(screen.getByRole('alert')).toHaveTextContent('entero');
    expect(value()).toBe('<absent>');
  });

  it('Number decimal acepta decimales', async () => {
    const user = userEvent.setup();
    render(<Harness schema={{ type: 'number' }} />);
    await user.type(screen.getByLabelText('p'), '0.25');
    expect(value()).toBe('0.25');
  });

  it('Boolean: muestra el valor por defecto y escribe el contrario', async () => {
    const user = userEvent.setup();
    render(<Harness schema={{ type: 'boolean', default: true }} />);
    const box = screen.getByLabelText('p');
    expect(box).toBeChecked();
    await user.click(box);
    expect(value()).toBe('false');
    await user.click(screen.getByRole('button', { name: 'Quitar p' }));
    expect(value()).toBe('<absent>');
    expect(box).toBeChecked();
  });

  it('Enum: elige un valor y vuelve a «sin valor»', async () => {
    const user = userEvent.setup();
    render(<Harness schema={{ enum: ['a', 'b'], default: 'a' }} />);
    const select = screen.getByLabelText('p');
    await user.selectOptions(select, 'b');
    expect(value()).toBe('"b"');
    await user.selectOptions(select, '(por defecto: a)');
    expect(value()).toBe('<absent>');
  });

  it('StringList: alta, edición y baja de elementos', async () => {
    const user = userEvent.setup();
    render(<Harness schema={{ type: 'array', items: { type: 'string' } }} />);
    await user.click(screen.getByRole('button', { name: 'Añadir elemento' }));
    await user.type(screen.getByLabelText('p 1'), 'uno');
    await user.click(screen.getByRole('button', { name: 'Añadir elemento' }));
    await user.type(screen.getByLabelText('p 2'), 'dos');
    expect(value()).toBe('["uno","dos"]');
    await user.click(screen.getByRole('button', { name: 'Quitar p 1' }));
    expect(value()).toBe('["dos"]');
  });

  it('Json: parsea, avisa del error sin escribir y acepta vacío', async () => {
    const user = userEvent.setup();
    render(<Harness schema={{ type: 'object' }} initial={{ a: 1 }} />);
    const area = screen.getByLabelText('p');
    await user.clear(area);
    expect(value()).toBe('<absent>');
    await user.click(area);
    await user.paste('{"b": [1, 2]}');
    expect(value()).toBe('{"b":[1,2]}');
    await user.clear(area);
    await user.paste('{"b": ');
    expect(screen.getByRole('alert')).toHaveTextContent('JSON no válido');
    expect(area).toHaveAttribute('aria-invalid', 'true');
    expect(value()).toBe('<absent>');
  });

  it('Code: Tab sangra en lugar de saltar de control, y Escape lo libera', async () => {
    const user = userEvent.setup();
    render(
      <>
        <Harness schema={{ type: 'string', 'x-editor': 'code:javascript' }} name="script" tag="ScriptStep" />
        <button type="button">siguiente</button>
      </>,
    );
    const area = screen.getByLabelText('script');
    expect(area).toHaveClass('inspector-mono');
    await user.click(area);
    await user.keyboard('a{Tab}b');
    expect(value()).toBe('"a  b"');
    expect(area).toHaveFocus();
    await user.keyboard('{Escape}{Tab}');
    // El siguiente control en el orden de tabulación es «Quitar», no el botón de después.
    expect(screen.getByRole('button', { name: 'Quitar script' })).toHaveFocus();
  });

  it('Prompt: elige una plantilla del workspace o escribe texto en línea', async () => {
    const user = userEvent.setup();
    render(<Harness schema={{ type: 'string' }} name="userPrompt" />);
    await user.selectOptions(screen.getByLabelText('Plantilla de userPrompt'), 'summarize');
    expect(value()).toBe('"summarize"');
    expect(screen.getByText(/plantilla «summarize»/)).toBeInTheDocument();
    await user.selectOptions(screen.getByLabelText('Plantilla de userPrompt'), '(texto en línea)');
    expect(value()).toBe('<absent>');
    await user.type(screen.getByLabelText('userPrompt'), 'Di hola');
    expect(value()).toBe('"Di hola"');
  });

  it('Perfil de LlmStep: selector de perfiles del entorno; conserva un perfil inexistente', async () => {
    const user = userEvent.setup();
    const { unmount } = render(<Harness schema={{ type: 'string' }} name="profileName" tag="LlmStep" />);
    await user.selectOptions(screen.getByLabelText('profileName'), 'Writer');
    expect(value()).toBe('"Writer"');
    unmount();
    render(<Harness schema={{ type: 'string' }} name="profileName" tag="LlmStep" initial="Viejo" />);
    expect(screen.getByRole('option', { name: 'Viejo (no existe en el entorno)' })).toBeInTheDocument();
  });

  it('«Quitar» solo aparece con valor y la ayuda muestra el valor por defecto', async () => {
    const user = userEvent.setup();
    render(<Harness schema={{ type: 'string', default: 'x' }} />);
    expect(screen.queryByRole('button', { name: 'Quitar p' })).not.toBeInTheDocument();
    expect(screen.getByText(/Por defecto: "x"/)).toBeInTheDocument();
    await user.type(screen.getByLabelText('p'), 'y');
    await user.click(screen.getByRole('button', { name: 'Quitar p' }));
    expect(value()).toBe('<absent>');
  });
});

describe('utilidades de campo', () => {
  it('numberError', () => {
    expect(numberError('', {})).toBeNull();
    expect(numberError('abc', {})).toMatch(/número/);
    expect(numberError('2.5', { integer: true })).toMatch(/entero/);
    expect(numberError('1', { min: 2 })).toMatch(/Mínimo 2/);
    expect(numberError('5', { max: 4 })).toMatch(/Máximo 4/);
    expect(numberError('3', { integer: true, min: 1, max: 5 })).toBeNull();
  });
  it('parseJsonText', () => {
    expect(parseJsonText('  ')).toEqual({ ok: true, value: undefined });
    expect(parseJsonText('[1]')).toEqual({ ok: true, value: [1] });
    expect(parseJsonText('{')).toMatchObject({ ok: false });
  });
});
