// Ayuda de un hook o validador dentro de su diálogo: pide el Markdown del tema al servidor (`GET /help/{topic}`, que lo lee de
// WorkflowDesigner.Core/Help/*.md, la única fuente) y lo pinta con el visor de shared/markdown, que se carga aparte la primera vez.
import { lazy, Suspense, useEffect, useState } from 'react';
import { errorMessage, useApi } from '../../state';

const MarkdownView = lazy(() => import('../../shared/markdown/MarkdownView'));

export interface HookHelpProps {
  /** Tema (`hook.postProcess`, `validator`, `resultValidator`, `hooks`). */
  topic: string;
}

export function HookHelp({ topic }: HookHelpProps) {
  const api = useApi();
  const [state, setState] = useState<{ markdown: string | null; error: string | null }>({ markdown: null, error: null });

  useEffect(() => {
    let alive = true;
    setState({ markdown: null, error: null });
    api
      .getHelp(topic)
      .then((help) => alive && setState({ markdown: help.markdown, error: null }))
      .catch((e: unknown) => alive && setState({ markdown: null, error: errorMessage(e) }));
    return () => {
      alive = false;
    };
  }, [api, topic]);

  return (
    <section role="region" aria-label="Ayuda" className="help-view" data-topic={topic}>
      {state.error ? (
        <p className="inspector-warning" role="alert">
          No se pudo leer la ayuda: {state.error}
        </p>
      ) : state.markdown === null ? (
        <p className="muted">Cargando la ayuda…</p>
      ) : (
        <Suspense fallback={<p className="muted">Cargando el visor…</p>}>
          <MarkdownView markdown={state.markdown} />
        </Suspense>
      )}
    </section>
  );
}

/** El tema de ayuda de un slot (el del servidor, o `hook.<slot>`), de un validador o, sin nada, la vista general. */
export function helpTopicOf(slot: { name: string; help?: string } | undefined, validatorKind?: 'stepValidator' | 'resultValidator'): string {
  if (slot) return slot.help ?? `hook.${slot.name}`;
  if (validatorKind) return validatorKind === 'resultValidator' ? 'resultValidator' : 'validator';
  return 'hooks';
}
