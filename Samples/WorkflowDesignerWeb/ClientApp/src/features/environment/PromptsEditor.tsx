import { useMemo } from 'react';
import { useTemplateCompletion } from '../../state';
import { scanTemplate } from './model/resourceChecks';
import { PluginPromptsSection } from './PluginPromptsSection';
import { ResourceEditor } from './ResourceEditor';
import { usePluginPrompts } from './usePluginPrompts';
import type { ResourceDrafts } from './useResourceDrafts';

/** Plantillas de prompt: texto libre; se listan las expresiones `{{ ... }}` que el motor interpolará. */
export function PromptsEditor({ drafts }: { drafts: ResourceDrafts }) {
  const plugins = usePluginPrompts();
  const templates = useTemplateCompletion();
  const completions = useMemo(() => [templates], [templates]);
  return (
    <div className="env-stack">
      <ResourceEditor
        kind="prompt"
        drafts={drafts}
        monospace={false}
        language="text"
        completions={completions}
        notes={(text) => {
          const { variables, unbalanced } = scanTemplate(text);
          return (
            <div className="env-notes">
              <p>
                Variables de plantilla:{' '}
                {variables.length === 0 ? (
                  <span className="muted">ninguna</span>
                ) : (
                  variables.map((v) => (
                    <code key={v} className="env-chip">
                      {`{{ ${v} }}`}
                    </code>
                  ))
                )}
              </p>
              {unbalanced && (
                <p className="ui-field__error" role="alert">
                  Hay una llave «{'{{'}» o «{'}}'}» sin pareja.
                </p>
              )}
            </div>
          );
        }}
      />
      <PluginPromptsSection groups={plugins.groups} load={plugins.load} packagePrompts={drafts.names} />
    </div>
  );
}
