// Campos dirigidos por esquema: tipos simples, enum, lista de textos y JSON validado.
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { describe, expect, it } from 'vitest';
import type { JsonSchema, JsonValue } from '../../../api/types';
import { schemaProps } from '../model/providerSchema';
import { SchemaFields } from './SchemaFields';

const schema: JsonSchema = {
  type: 'object',
  properties: {
    Name: { type: 'string', default: 'dflt', description: 'Un nombre.', 'x-path': 'Inference.Options.Name', 'x-scope': ['provider'] },
    Secret: { type: ['null', 'string'], format: 'password', 'x-secret': true, 'x-path': 'Inference.Options.Secret', 'x-scope': ['provider'] },
    Mode: { type: 'string', enum: ['a', 'b'], 'x-path': 'Inference.Options.Mode', 'x-scope': ['provider'] },
    McpServers: { type: ['null', 'array'], items: { type: 'object' }, 'x-path': 'Inference.Options.McpServers', 'x-scope': ['provider'] },
  },
};

function Harness({ onWrite }: { onWrite: (path: string, value: JsonValue | undefined) => void }) {
  const [values, setValues] = useState<Record<string, JsonValue | undefined>>({});
  return (
    <SchemaFields
      props={schemaProps(schema)}
      read={(path) => values[path]}
      write={(path, value) => {
        onWrite(path, value);
        setValues((v) => ({ ...v, [path]: value }));
      }}
    />
  );
}

describe('SchemaFields', () => {
  it('texto con el valor por defecto como placeholder, secreto como contraseña y enum como desplegable', async () => {
    const user = userEvent.setup();
    const writes: [string, JsonValue | undefined][] = [];
    render(<Harness onWrite={(p, v) => writes.push([p, v])} />);
    expect(screen.getByLabelText('Name')).toHaveAttribute('placeholder', 'dflt');
    expect(screen.getByLabelText('Secret')).toHaveAttribute('type', 'password');
    await user.selectOptions(screen.getByLabelText('Mode'), 'b');
    expect(writes.at(-1)).toEqual(['Inference.Options.Mode', 'b']);
    await user.selectOptions(screen.getByLabelText('Mode'), '');
    expect(writes.at(-1)).toEqual(['Inference.Options.Mode', undefined]);
  });

  it('lo complejo es un campo JSON: solo escribe si es JSON válido, avisa si no y vacío lo quita', async () => {
    const user = userEvent.setup();
    const writes: [string, JsonValue | undefined][] = [];
    render(<Harness onWrite={(p, v) => writes.push([p, v])} />);
    const field = screen.getByLabelText('McpServers');
    await user.click(field);
    await user.paste('[{"a":');
    expect(screen.getByRole('alert')).toHaveTextContent('no es JSON válido');
    expect(writes).toEqual([]);
    await user.clear(field);
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    await user.click(field);
    await user.paste('[{"a":1}]');
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(writes.at(-1)).toEqual(['Inference.Options.McpServers', [{ a: 1 }]]);
    await user.clear(field);
    expect(writes.at(-1)).toEqual(['Inference.Options.McpServers', undefined]);
  });
});
