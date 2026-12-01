// «Insertada desde X» (§7.7, caso 29): de qué plantilla vienen los steps y si esta ha cambiado desde la inserción. Es informativo:
// el step es una copia y corregir la plantilla no lo corrige.
import { useTemplateOrigins } from '../../state';

export function TemplateOriginNote({ stepId }: { stepId: string }) {
  const { originOf } = useTemplateOrigins();
  const origin = originOf(stepId);
  if (!origin) return null;
  const status =
    origin.status === 'changed'
      ? ' (la plantilla ha cambiado desde entonces)'
      : origin.status === 'missing'
        ? ' (la plantilla ya no está en la biblioteca)'
        : '';
  return (
    <p className={`inspector-origin${origin.status === 'unchanged' ? '' : ' inspector-origin--stale'}`} role="note" data-origin-status={origin.status}>
      Insertada desde «{origin.template}»{status}. Es una copia: cambiar la plantilla no cambia este step.
    </p>
  );
}
