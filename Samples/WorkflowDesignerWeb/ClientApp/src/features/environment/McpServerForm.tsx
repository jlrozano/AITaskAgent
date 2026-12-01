import { Button, Field } from '../../shared/ui';
import { NumberField } from './forms/NumberField';
import { SecretMapEditor } from './forms/SecretMapEditor';
import { StringListEditor } from './forms/StringListEditor';
import { MCP_TRANSPORTS, issueFor, type EnvIssue } from './model/environmentValidation';
import type { McpServerModel } from './model/types';

export interface McpServerFormProps {
  server: McpServerModel;
  issues: EnvIssue[];
  onChange: (patch: Partial<McpServerModel>) => void;
  onDelete: () => void;
}

const SECRET_HINT = 'Los valores son secretos: se guardan cifrados y no se vuelven a mostrar. ${VARIABLE} se guarda en claro.';

export function McpServerForm({ server, issues, onChange, onDelete }: McpServerFormProps) {
  const at = (field: string) => issueFor(issues, server.uid, field);
  const known = (MCP_TRANSPORTS as readonly string[]).includes(server.transport);
  return (
    <form className="env-form" aria-label={`Servidor MCP ${server.name}`} onSubmit={(e) => e.preventDefault()}>
      <div className="env-form__head">
        <h3>{server.name || '(sin nombre)'}</h3>
        <Button variant="danger" size="sm" onClick={onDelete}>
          Borrar servidor
        </Button>
      </div>
      <div className="env-grid">
        <Field label="Nombre" required error={at('name')} hint="Los secretos guardados se asocian al nombre: si lo cambias habrá que volver a introducirlos.">
          {(c) => <input {...c} value={server.name} onChange={(e) => onChange({ name: e.target.value })} />}
        </Field>
        <Field label="Transporte" error={at('transport')}>
          {(c) => (
            <select {...c} value={server.transport} onChange={(e) => onChange({ transport: e.target.value })}>
              {!known && <option value={server.transport}>{`${server.transport} (no válido)`}</option>}
              {MCP_TRANSPORTS.map((t) => (
                <option key={t} value={t}>
                  {t}
                </option>
              ))}
            </select>
          )}
        </Field>
        <NumberField label="Timeout (s)" value={server.timeoutSeconds} min={1} error={at('timeoutSeconds')} onChange={(timeoutSeconds) => onChange({ timeoutSeconds })} />
      </div>
      {server.transport === 'Stdio' ? (
        <>
          <div className="env-grid">
            <Field label="Comando" required error={at('command')}>
              {(c) => <input {...c} value={server.command} onChange={(e) => onChange({ command: e.target.value })} />}
            </Field>
            <Field label="Carpeta de trabajo" hint="Vacío = la del servidor.">
              {(c) => <input {...c} value={server.workingDirectory} onChange={(e) => onChange({ workingDirectory: e.target.value })} />}
            </Field>
          </div>
          <StringListEditor label="Argumentos" items={server.arguments} onChange={(args) => onChange({ arguments: args })} />
          <SecretMapEditor
            label="Variables de entorno"
            hint={SECRET_HINT}
            rows={server.environment}
            onChange={(environment) => onChange({ environment })}
            errorOf={(i) => at(`environment.${i}`)}
          />
        </>
      ) : (
        <>
          <Field label="URL" required error={at('url')}>
            {(c) => <input {...c} value={server.url} onChange={(e) => onChange({ url: e.target.value })} />}
          </Field>
          <SecretMapEditor
            label="Cabeceras"
            hint={SECRET_HINT}
            rows={server.headers}
            onChange={(headers) => onChange({ headers })}
            errorOf={(i) => at(`headers.${i}`)}
          />
        </>
      )}
    </form>
  );
}
