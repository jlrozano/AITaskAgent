import { Button } from '../../shared/ui';
import { useCatalog } from '../../state';
import { NumberField } from './forms/NumberField';
import { issueFor } from './model/environmentValidation';
import { effectiveStepSeconds, FALLBACK_TIMEOUT_DEFAULTS, formatSeconds, inheritedStepSeconds, stepTimeoutRows } from './model/timeouts';
import type { TimeoutsModel } from './model/types';
import type { EnvTabProps } from './tabProps';

/** Pestaña «Tiempos»: cuánto puede tardar todo el workflow, un step, cada tipo de step y una llamada a herramienta. */
export function TimeoutsEditor({ model, update, issues }: EnvTabProps) {
  const { steps, timeoutDefaults } = useCatalog();
  const defaults = timeoutDefaults ?? FALLBACK_TIMEOUT_DEFAULTS;
  const errorOf = (field: string) => issueFor(issues, null, field);
  const set = (patch: Partial<TimeoutsModel>) => update((m) => ({ ...m, timeouts: { ...m.timeouts, ...patch } }));
  const setStep = (tag: string, seconds: number | undefined) => {
    const next = { ...model.timeouts.steps };
    if (seconds === undefined) delete next[tag];
    else next[tag] = seconds;
    set({ steps: next });
  };
  const rows = stepTimeoutRows(steps, defaults, model);
  const workflowSeconds = model.timeouts.workflow ?? defaults.defaultWorkflowSeconds;

  return (
    <div className="env-stack">
      <p className="muted">
        Todos los valores son segundos enteros (entre 1 y {defaults.maxSeconds}). Vacío = el valor por defecto que se indica. Un step que
        trae su propia propiedad <code>timeout</code> en el YAML la conserva: los límites de aquí solo se aplican a los que no la tienen.
        Cuando un step supera su límite, el error dice cuál (<code>Step outliner exceeded its limit of 300 s</code>) y es de tipo{' '}
        <code>Timeout</code>.
      </p>
      <fieldset>
        <legend>Límites generales</legend>
        <div className="env-grid">
          <NumberField
            label="Workflow completo (s)"
            value={model.timeouts.workflow}
            onChange={(v) => set({ workflow: v })}
            error={errorOf('timeouts.workflow')}
            placeholder={String(defaults.defaultWorkflowSeconds)}
            hint={`Todo el proceso, de principio a fin (también una reanudación). Por defecto ${formatSeconds(defaults.defaultWorkflowSeconds)}. Se aplica además del límite de cada step.`}
            min={1}
            step={1}
          />
          <NumberField
            label="Step por defecto (s)"
            value={model.timeouts.step}
            onChange={(v) => set({ step: v })}
            error={errorOf('timeouts.step')}
            placeholder={String(defaults.defaultStepSeconds)}
            hint={`Un step cuyo tipo no tiene valor propio abajo. Por defecto ${formatSeconds(defaults.defaultStepSeconds)} (el del framework es 1 min, que corta cualquier modelo lento).`}
            min={1}
            step={1}
          />
          <NumberField
            label="Llamada a herramienta (s)"
            value={model.timeouts.tool}
            onChange={(v) => set({ tool: v })}
            error={errorOf('timeouts.tool')}
            placeholder="sin límite"
            hint="Cada llamada del modelo a una herramienta que no trae su propio límite. Vacío = sin límite (la acota el step que la llama). Si salta, la llamada acaba con error, el modelo lo recibe y el step sigue. Las de MCP no lo usan."
            min={1}
            step={1}
          />
        </div>
      </fieldset>
      <fieldset>
        <legend>Por tipo de step</legend>
        <p className="ui-field__hint">
          Vacío = el límite de «Step por defecto». Los tipos que contienen otros steps (grupo, bucle, paralelo, switch) sin valor propio usan el
          del workflow ({formatSeconds(workflowSeconds)}): su duración es la suma de la de sus hijos, que ya tienen el suyo.
        </p>
        <div className="env-grid">
          {rows.map((row) => (
            <NumberField
              key={row.tag}
              label={`${row.tag} (s)`}
              value={model.timeouts.steps[row.tag]}
              onChange={(v) => setStep(row.tag, v)}
              error={errorOf(`timeouts.steps.${row.tag}`)}
              placeholder={String(inheritedStepSeconds(row, model, defaults))}
              hint={
                !row.known
                  ? 'No es un tipo de step de este motor: el valor se conserva pero no se aplica.'
                  : `Ahora: ${formatSeconds(effectiveStepSeconds(row, model, defaults))}${row.container && model.timeouts.steps[row.tag] === undefined ? ' (el del workflow)' : ''}.`
              }
              min={1}
              step={1}
            />
          ))}
        </div>
        {Object.keys(model.timeouts.steps).length > 0 && (
          <Button size="sm" onClick={() => set({ steps: {} })}>
            Quitar todos los límites por tipo
          </Button>
        )}
      </fieldset>
      <fieldset>
        <legend>Otros límites de tiempo (se editan en su sitio)</legend>
        <ul className="env-timers">
          <li>
            <strong>Llamadas al modelo.</strong> «Timeout (s)» (por intento, sin streaming; 600 s por defecto) y «Inactividad del streaming (s)»
            (120 s por defecto) están en la sección «Inferencia» de cada proveedor y de cada perfil; el del perfil gana al del proveedor.
          </li>
          <li>
            <strong>Servidores MCP.</strong> <code>TimeoutSeconds</code> (1-600, 30 por defecto) en la pestaña «Herramientas», por servidor:
            limita cada llamada a una herramienta de ese servidor, sea cual sea el transporte (también <code>Stdio</code>).
          </li>
          <li>
            <strong>ScriptStep.</strong> <code>timeoutMs</code> (5000 por defecto) está en el inspector del propio step; corta el script por dentro
            y el límite de este tipo, por fuera: manda el menor.
          </li>
          <li>
            <strong>Un step concreto.</strong> Su propiedad <code>timeout</code> (formato <code>hh:mm:ss</code>) gana a los límites de esta pestaña.
          </li>
          <li>
            <strong>Herramientas.</strong> «Llamada a herramienta» es <code>AITaskAgent:Timeouts:DefaultToolTimeout</code>: el framework lo lee
            como límite opcional de cada llamada a una herramienta (las de archivos incluidas), sin límite por defecto. Una herramienta que fija
            su propio <code>ExecutionTimeout</code> lo sustituye, y las de MCP usan el <code>TimeoutSeconds</code> de su servidor.
          </li>
        </ul>
      </fieldset>
    </div>
  );
}
