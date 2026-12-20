import { Field } from '../../../shared/ui';
import type { InferenceModel } from '../model/types';
import { KeyValueEditor } from './KeyValueEditor';
import { NumberField, TriStateField } from './NumberField';

export interface InferenceEditorProps {
  /** Distingue los controles de varios editores en pantalla («Perfil Writer», «Proveedor X»). */
  scope: string;
  value: InferenceModel;
  onChange: (value: InferenceModel) => void;
  /** Error de un campo (`temperature`, `topP`, `maxTokens`, `requestTimeoutSeconds`, `streamingInactivityTimeoutSeconds`, `options.<i>`). */
  errorOf?: (field: string) => string | null;
}

/** Parámetros de inferencia: se aplica el de más específico a menos (perfil → proveedor); vacío = heredar. */
export function InferenceEditor({ scope, value, onChange, errorOf }: InferenceEditorProps) {
  const patch = (change: Partial<InferenceModel>) => onChange({ ...value, ...change });
  const err = (field: string) => errorOf?.(field) ?? null;
  return (
    <fieldset className="env-inference">
      <legend>Inferencia ({scope})</legend>
      <div className="env-grid">
        <NumberField label="Temperatura" value={value.temperature} onChange={(v) => patch({ temperature: v })} error={err('temperature')} min={0} />
        <NumberField label="topP" value={value.topP} onChange={(v) => patch({ topP: v })} error={err('topP')} min={0} />
        <NumberField label="maxTokens" value={value.maxTokens} onChange={(v) => patch({ maxTokens: v })} error={err('maxTokens')} min={1} step={1} />
        <NumberField
          label="Timeout (s)"
          value={value.requestTimeoutSeconds}
          onChange={(v) => patch({ requestTimeoutSeconds: v })}
          error={err('requestTimeoutSeconds')}
          hint="Por intento de una llamada sin streaming. 0 desactiva el timeout."
          min={0}
        />
        <NumberField
          label="Inactividad del streaming (s)"
          value={value.streamingInactivityTimeoutSeconds}
          onChange={(v) => patch({ streamingInactivityTimeoutSeconds: v })}
          error={err('streamingInactivityTimeoutSeconds')}
          hint="Espera máxima al siguiente fragmento (solo con streaming). 0 la desactiva."
          min={0}
        />
        <TriStateField label="Streaming" value={value.useStreaming} onChange={(v) => patch({ useStreaming: v })} />
        <TriStateField label="Salida JSON" value={value.jsonSupport} onChange={(v) => patch({ jsonSupport: v })} />
      </div>
      <Field label="Secuencias de parada (una por línea)">
        {(control) => (
          <textarea
            {...control}
            rows={2}
            value={value.stop.join('\n')}
            onChange={(e) => patch({ stop: e.target.value === '' ? [] : e.target.value.split('\n') })}
          />
        )}
      </Field>
      <KeyValueEditor label="Opciones" rows={value.options} onChange={(options) => patch({ options })} errorOf={(i) => err(`options.${i}`)} />
    </fieldset>
  );
}
