import { useEffect, useState } from 'react';
import { CodeEditor } from '../../shared/code';
import { Field } from '../../shared/ui';
import { errorMessage } from '../../state';
import { sameName } from './model/environmentOps';
import type { PluginPromptGroup } from './usePluginPrompts';

export interface PluginPromptsSectionProps {
  groups: PluginPromptGroup[];
  load: (id: string, name: string) => Promise<string>;
  /** Nombres de los prompts del paquete: uno con el mismo nombre tapa al del plugin (el paquete va primero). */
  packagePrompts: string[];
}

interface Selected {
  plugin: string;
  name: string;
}

/**
 * «De plugins»: los prompts que traen los plugins cargados, agrupados por plugin. Se abren para leerlos y nada más: ni se editan, ni se
 * guardan, ni se renombran, ni se borran (no es del paquete). Un rol puede usar su nombre como SystemPrompt igual que uno del paquete.
 */
export function PluginPromptsSection({ groups, load, packagePrompts }: PluginPromptsSectionProps) {
  const [selected, setSelected] = useState<Selected | null>(null);
  const [text, setText] = useState<{ key: string; value: string } | { key: string; error: string } | null>(null);
  const key = selected ? `${selected.plugin}/${selected.name}` : null;

  useEffect(() => {
    if (!selected || key === null) return;
    let alive = true;
    load(selected.plugin, selected.name).then(
      (value) => alive && setText({ key, value }),
      (e: unknown) => alive && setText({ key, error: errorMessage(e) }),
    );
    return () => {
      alive = false;
    };
  }, [selected, key, load]);

  if (groups.length === 0) return null;
  const shown = text !== null && text.key === key ? text : null;

  return (
    <section className="env-plugin-prompts" aria-label="Prompts de plugins">
      <h3>De plugins</h3>
      <p className="muted env-hint">Solo lectura: los trae el plugin y no se pueden editar ni borrar aquí. Úsalos por su nombre (por ejemplo como SystemPrompt de un rol).</p>
      <div className="env-split">
        <div className="env-list">
          {groups.map((group) => (
            <div key={group.id} className="env-plugin-group">
              <p className="env-plugin-group__head">
                <strong>{group.id}</strong> <span className="env-badge">Plugin</span>
              </p>
              <ul aria-label={`Prompts de ${group.id}`}>
                {group.names.map((name) => (
                  <li key={name}>
                    <button
                      type="button"
                      className="env-list__item"
                      aria-pressed={selected?.plugin === group.id && selected.name === name}
                      onClick={() => setSelected({ plugin: group.id, name })}
                    >
                      {name}
                      {packagePrompts.some((p) => sameName(p, name)) && <span className="env-list__flag"> (tapado por el del paquete)</span>}
                    </button>
                  </li>
                ))}
              </ul>
            </div>
          ))}
        </div>
        {selected ? (
          <div className="env-form">
            <div className="env-form__head">
              <h3>
                {selected.name} <span className="env-badge">Plugin {selected.plugin}</span>
              </h3>
            </div>
            {shown === null ? (
              <p className="muted">Cargando…</p>
            ) : 'error' in shown ? (
              <p role="alert" className="ui-field__error">
                No se pudo cargar: {shown.error}
              </p>
            ) : (
              <Field label={`Contenido del prompt ${selected.name} (solo lectura)`}>
                {(c) => <CodeEditor {...c} className="env-editor" language="text" rows={18} readOnly value={shown.value} />}
              </Field>
            )}
          </div>
        ) : (
          <p className="muted">Elige un prompt para leerlo.</p>
        )}
      </div>
    </section>
  );
}
