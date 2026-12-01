import { useState } from 'react';
import { Button } from '../../shared/ui';
import { EntityList } from './forms/EntityList';
import { addMcpServer, removeMcpServer, updateMcpServer } from './model/environmentOps';
import { McpServerForm } from './McpServerForm';
import type { EnvTabProps } from './tabProps';

/** Servidores MCP: lista maestra y formulario del seleccionado. */
export function McpEditor({ model, update, issues }: EnvTabProps) {
  const [selected, setSelected] = useState<string | null>(null);
  const current = model.mcp.find((s) => s.uid === selected) ?? model.mcp[0];
  const warning = issues.find((i) => i.code === 'mcp-multiple');

  const add = () => {
    const next = addMcpServer(model);
    update(() => next.model);
    setSelected(next.uid);
  };

  return (
    <fieldset>
      <legend>Servidores MCP</legend>
      {warning && (
        <p className="env-warning" role="note">
          {warning.message}
        </p>
      )}
      <div className="env-split">
        <EntityList
          label="Servidores MCP"
          items={model.mcp.map((s) => ({ id: s.uid, label: s.name, invalid: issues.some((i) => i.uid === s.uid && i.severity === 'error') }))}
          selectedId={current?.uid ?? null}
          onSelect={setSelected}
          emptyText="No hay servidores MCP."
          footer={<Button onClick={add}>Añadir servidor MCP</Button>}
        />
        {current ? (
          <McpServerForm
            key={current.uid}
            server={current}
            issues={issues}
            onChange={(patch) => update((m) => updateMcpServer(m, current.uid, patch))}
            onDelete={() => {
              update((m) => removeMcpServer(m, current.uid));
              setSelected(null);
            }}
          />
        ) : (
          <p className="muted">Añade un servidor MCP para dar tools externas a los LlmStep.</p>
        )}
      </div>
    </fieldset>
  );
}
