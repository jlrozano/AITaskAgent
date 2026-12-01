import type { JsonSchema, JsonSchemaType } from '../../api/types';

const MAX_DEPTH = 6;

function typeLabel(schema: JsonSchema): string {
  const t: JsonSchemaType | JsonSchemaType[] | undefined = schema.type;
  if (Array.isArray(t)) return t.join(' | ');
  if (t) return t;
  if (schema.enum) return 'enum';
  return schema.oneOf || schema.anyOf ? 'oneOf' : '—';
}

interface NodeProps {
  name: string;
  schema: JsonSchema;
  required: boolean;
  depth: number;
}

/** Un campo marcado `"x-secret": true` (o de formato `password`): su valor nunca se pinta. */
const isSecret = (schema: JsonSchema) => schema['x-secret'] === true || schema.format === 'password';
const MASK = '••••••••';

function SchemaNode({ name, schema, required, depth }: NodeProps) {
  const secret = isSecret(schema);
  const children: [string, JsonSchema, boolean][] = Object.entries(schema.properties ?? {}).map(([key, child]) => [key, child, schema.required?.includes(key) ?? false]);
  if (schema.items) children.push(['[ ]', schema.items, false]);
  if (typeof schema.additionalProperties === 'object') children.push(['{clave}', schema.additionalProperties, false]);
  return (
    <li>
      <span className="env-tree__name">{name}</span> <code>{typeLabel(schema)}</code>
      {required && <span className="env-tree__req"> obligatorio</span>}
      {schema.enum && <span className="muted"> ∈ {schema.enum.map((v) => JSON.stringify(v)).join(', ')}</span>}
      {secret && (
        <span className="env-tree__secret" title="Valor secreto: no se enseña ni se cifra aquí (usa ${VAR})">
          {' '}
          secreto
        </span>
      )}
      {schema.default !== undefined && <span className="muted"> por defecto {secret ? MASK : JSON.stringify(schema.default)}</span>}
      {schema.description && <span className="muted"> — {schema.description}</span>}
      {children.length > 0 &&
        (depth >= MAX_DEPTH ? (
          <span className="muted"> …</span>
        ) : (
          <ul>
            {children.map(([key, child, req]) => (
              <SchemaNode key={key} name={key} schema={child} required={req} depth={depth + 1} />
            ))}
          </ul>
        ))}
    </li>
  );
}

/** Árbol de campos de un JSON Schema (solo lectura): propiedades, items y additionalProperties, hasta MAX_DEPTH. */
export function SchemaTree({ schema }: { schema: JsonSchema }) {
  const roots = Object.entries(schema.properties ?? {});
  if (roots.length === 0 && !schema.items && typeof schema.additionalProperties !== 'object') {
    return <p className="muted">El schema no declara campos.</p>;
  }
  return (
    <ul className="env-tree">
      {roots.map(([key, child]) => (
        <SchemaNode key={key} name={key} schema={child} required={schema.required?.includes(key) ?? false} depth={1} />
      ))}
      {schema.items && <SchemaNode name="[ ]" schema={schema.items} required={false} depth={1} />}
      {typeof schema.additionalProperties === 'object' && <SchemaNode name="{clave}" schema={schema.additionalProperties} required={false} depth={1} />}
    </ul>
  );
}
