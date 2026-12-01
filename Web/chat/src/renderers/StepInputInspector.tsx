// Inspector de la entrada de un paso `llm` (`step.input`): modelo, herramientas disponibles, instrucciones del sistema y mensaje.
import type { Labels } from "../labels.ts";
import type { AgentNodePart } from "../state.ts";
import { JsonView } from "./JsonView.tsx";
import { Modal } from "./Modal.tsx";
import { nodeTitle } from "./NodeIcons.tsx";

const TESTIDS = { dialog: "step-inspector", backdrop: "step-inspector-backdrop", close: "step-inspector-close" };

export function StepInputInspector({ part, labels, onClose }: { part: AgentNodePart; labels: Labels; onClose: () => void }) {
  const input = part.input ?? {};
  const tools = input.tools ?? [];
  return (
    <Modal onClose={onClose} closeLabel={labels.close} testIds={TESTIDS} title={<>{labels.stepInspectorTitle}: {nodeTitle(part)}</>}>
      {input.model ? (
        <section className="atc-modal-section" data-testid="step-input-model">
          <dl className="atc-modal-dl">
            <dt>{labels.stepInputModel}</dt>
            <dd><code>{input.model}</code></dd>
          </dl>
        </section>
      ) : null}
      {tools.length > 0 ? (
        <section className="atc-modal-section" data-testid="step-input-tools">
          <h4>{labels.stepInputTools}</h4>
          <JsonView value={tools} labels={labels} />
        </section>
      ) : null}
      {input.system ? (
        <section className="atc-modal-section" data-testid="step-input-system">
          <h4>{labels.stepInputSystem}</h4>
          <JsonView value={input.system} labels={labels} />
        </section>
      ) : null}
      {input.user ? (
        <section className="atc-modal-section" data-testid="step-input-user">
          <h4>{labels.stepInputUser}</h4>
          <JsonView value={input.user} labels={labels} />
        </section>
      ) : null}
      {part.inputTruncated ? <p className="atc-modal-warn" data-testid="step-input-truncated">{labels.stepInputTruncated}</p> : null}
    </Modal>
  );
}
