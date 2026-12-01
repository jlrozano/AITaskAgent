// Sección plegable «Contexto inicial»: metadatos JSON y conversationId que se envían al arrancar la ejecución.
import { CodeEditor } from '../../shared/code';
import { Field } from '../../shared/ui';
import type { RunContextState } from './useRunContext';

export function InitialContextEditor({ context }: { context: RunContextState }) {
  const { metadataText, conversationId, parsed } = context;
  return (
    <details className="runs-context">
      <summary>Contexto inicial{parsed.ok && parsed.value ? ' (con datos)' : ''}</summary>
      <Field label="Metadatos (JSON)" error={parsed.ok ? null : parsed.message} hint="Objeto con variables iniciales del contexto. Vacío = ninguna.">
        {(control) => (
          <CodeEditor {...control} className="runs-input__text" language="json" rows={3} value={metadataText} onChange={context.setMetadataText} />
        )}
      </Field>
      <Field label="conversationId" hint="Retoma una conversación guardada; si no existe, se crea vacía con ese id.">
        {(control) => <input {...control} value={conversationId} onChange={(e) => context.setConversationId(e.target.value)} />}
      </Field>
    </details>
  );
}
