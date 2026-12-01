// Selector Sesión | Ejecución única: la sesión es una conversación multi-turno; la ejecución única es la de siempre.
export type RunMode = 'session' | 'single';

const MODES: readonly { id: RunMode; label: string; hint: string }[] = [
  { id: 'session', label: 'Sesión', hint: 'Conversación con varios turnos' },
  { id: 'single', label: 'Ejecución única', hint: 'Una ejecución suelta, con contexto inicial' },
];

export function RunModeSwitch({ value, onChange }: { value: RunMode; onChange: (mode: RunMode) => void }) {
  return (
    <div className="runs-mode" role="radiogroup" aria-label="Modo de ejecución">
      {MODES.map((mode) => (
        <label key={mode.id} className={value === mode.id ? 'runs-mode__item runs-mode__item--on' : 'runs-mode__item'} title={mode.hint}>
          <input type="radio" name="runs-mode" className="visually-hidden" checked={value === mode.id} onChange={() => onChange(mode.id)} />
          {mode.label}
        </label>
      ))}
    </div>
  );
}
