import { FileToolsForm } from './FileToolsForm';
import { McpEditor } from './McpEditor';
import type { EnvTabProps } from './tabProps';

/** Pestaña «Herramientas»: las tools que el entorno ofrece a los LlmStep (FileTools y servidores MCP). */
export function ToolsEditor(props: EnvTabProps) {
  const { model, update } = props;
  return (
    <div className="env-stack">
      <FileToolsForm value={model.fileTools} onChange={(patch) => update((m) => ({ ...m, fileTools: { ...m.fileTools, ...patch } }))} />
      <McpEditor {...props} />
    </div>
  );
}
