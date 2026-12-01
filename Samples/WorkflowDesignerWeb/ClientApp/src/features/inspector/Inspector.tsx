// Inspector del diseñador. Sin props: edita los steps de useWorkflow().selectedIds (uno o varios); sin selección, el workflow.
// Escribe solo con useWorkflow().inspectorActions (sus rechazos se muestran aquí, no en el lienzo). Véase src/features/README.md.
import './inspector.css';
import { useMemo } from 'react';
import type { StepNodeDto } from '../../api/types';
import { findStep } from '../../domain';
import { useWorkflow } from '../../state';
import { InspectorNotice } from './InspectorNotice';
import { StepInspector } from './StepInspector';
import { WorkflowSettings } from './WorkflowSettings';

export function Inspector() {
  const { document, selectedIds } = useWorkflow();
  const steps = useMemo(
    () => selectedIds.map((id) => findStep(document, id)).filter((s): s is StepNodeDto => s !== undefined),
    [document, selectedIds],
  );
  return (
    <>
      <InspectorNotice />
      {steps.length > 0 ? <StepInspector steps={steps} /> : <WorkflowSettings />}
    </>
  );
}
