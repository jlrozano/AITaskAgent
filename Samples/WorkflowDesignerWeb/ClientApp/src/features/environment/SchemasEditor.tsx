import { JSON_SCHEMA_META } from '../../shared/code';
import { Button } from '../../shared/ui';
import { useWorkflow } from '../../state';
import { formatJsonText, schemaUsage } from './model/resourceChecks';
import { ResourceEditor } from './ResourceEditor';
import type { ResourceDrafts } from './useResourceDrafts';

/** Schemas JSON: editor de texto con validación de parseo y de forma de JSON Schema, y formateo. */
export function SchemasEditor({ drafts }: { drafts: ResourceDrafts }) {
  const { document } = useWorkflow();
  return (
    <ResourceEditor
      kind="schema"
      drafts={drafts}
      language="json"
      jsonSchema={JSON_SCHEMA_META}
      usageOf={(name) => schemaUsage(document, name).map((u) => `Step «${u.stepId}» (${u.field}) del workflow abierto`)}
      toolbar={(name, text, setText) => {
        const formatted = formatJsonText(text);
        return (
          <Button size="sm" disabled={formatted === null || formatted === text} aria-label={`Formatear ${name}`} onClick={() => formatted !== null && setText(formatted)}>
            Formatear
          </Button>
        );
      }}
    />
  );
}
