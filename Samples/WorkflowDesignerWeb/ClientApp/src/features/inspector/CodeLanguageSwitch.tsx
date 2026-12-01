// «Lenguaje» de un step de código: JavaScript (ScriptStep) o C# (CSharpStep). Elegir el otro cambia el tipo del step en un solo paso de
// deshacer (src/domain/codeLanguage.ts): el código anterior queda comentado bajo un cuerpo mínimo válido y se avisa de las propiedades
// que el tipo nuevo no tiene. Solo aparece si el catálogo tiene los dos tipos.
import { useState } from 'react';
import type { StepNodeDto, StepTypeDto } from '../../api/types';
import { CODE_STEP_TYPES, changeCodeLanguage, codeLanguageOf, type CodeStepLanguage } from '../../domain/codeLanguage';
import type { StepPatch } from '../../domain';

const NOTES: Record<CodeStepLanguage, string> = {
  javascript: 'Se ejecuta en un proceso aislado (V8), con límites de tiempo y memoria; ve input, context y las librerías declaradas en uses.',
  csharp: 'Se compila con el C# del paquete (csharp/shared.cs) y se ejecuta dentro del proceso del backend: el paquete pedirá confianza.',
};

export interface CodeLanguageSwitchProps {
  step: StepNodeDto;
  byTag: Record<string, StepTypeDto | undefined>;
  onChange: (patch: StepPatch) => void;
}

export function CodeLanguageSwitch({ step, byTag, onChange }: CodeLanguageSwitchProps) {
  const [notice, setNotice] = useState<string | null>(null);
  const current = codeLanguageOf(step);
  if (current === null || !byTag[CODE_STEP_TYPES.javascript.tag] || !byTag[CODE_STEP_TYPES.csharp.tag]) return null;

  const choose = (to: CodeStepLanguage) => {
    const change = changeCodeLanguage(step, to, byTag[CODE_STEP_TYPES[to].tag]?.parameters);
    if (!change) return;
    onChange(change.patch);
    const dropped = change.dropped.length > 0 ? ` Se quitaron las propiedades que ${CODE_STEP_TYPES[to].tag} no tiene: ${change.dropped.join(', ')}.` : '';
    setNotice(`Ahora es un ${CODE_STEP_TYPES[to].tag}: el código anterior queda comentado para reescribirlo.${dropped} Ctrl+Z lo deshace.`);
  };

  return (
    <section aria-label="Lenguaje del código" className="inspector-language">
      <div role="radiogroup" aria-label="Lenguaje" className="inspector-language__options">
        <span className="inspector-language__label" aria-hidden="true">
          Lenguaje
        </span>
        {(['javascript', 'csharp'] as const).map((language) => (
          <button
            key={language}
            type="button"
            role="radio"
            aria-checked={current === language}
            className={['inspector-language__chip', current === language ? 'inspector-language__chip--on' : ''].filter(Boolean).join(' ')}
            tabIndex={current === language ? 0 : -1}
            onClick={() => choose(language)}
            onKeyDown={(e) => {
              // Radio: las flechas cambian de opción (y de lenguaje), como en un grupo de radios nativo.
              if (!['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown'].includes(e.key)) return;
              e.preventDefault();
              const other = language === 'javascript' ? 'csharp' : 'javascript';
              choose(other);
              (e.currentTarget.parentElement?.querySelector<HTMLButtonElement>(`[data-language="${other}"]`))?.focus();
            }}
            data-language={language}
          >
            {CODE_STEP_TYPES[language].label}
          </button>
        ))}
      </div>
      <p className="inspector-note">{NOTES[current]}</p>
      {notice && (
        <p className="inspector-note" role="status">
          {notice}
        </p>
      )}
    </section>
  );
}
