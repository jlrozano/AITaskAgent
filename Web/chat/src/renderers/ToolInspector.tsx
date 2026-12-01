// Inspector de herramienta: modal con la entrada y la salida de una llamada (visor JSON plegable).
import type { Labels } from "../labels.ts";
import type { ToolPart } from "../state.ts";
import { JsonView } from "./JsonView.tsx";
import { Modal } from "./Modal.tsx";
import { nodeTitle } from "./NodeIcons.tsx";

export function ToolInspector({ part, labels, onClose }: { part: ToolPart; labels: Labels; onClose: () => void }) {
  const failed = part.status === "error";
  const hasInput = part.input !== undefined && part.input !== null && !(typeof part.input === "object" && Object.keys(part.input as object).length === 0);
  const hasOutput = part.output !== undefined;
  const title = nodeTitle(part);
  const hasDisplay = part.displayStart !== undefined || part.displayEnd !== undefined;
  return (
    <Modal
      onClose={onClose}
      closeLabel={labels.close}
      title={
        <>
          {labels.toolInspectorTitle}: {title}
          {title !== part.name ? <code className="atc-modal-name">{part.name}</code> : null}
        </>
      }
    >
      {hasDisplay || part.label ? (
        <section className="atc-modal-section" data-testid="tool-names">
          <dl className="atc-modal-dl">
            <dt>{labels.toolTechName}</dt>
            <dd><code data-testid="tool-tech-name">{part.name}</code></dd>
            {part.displayStart !== undefined ? (<><dt>{labels.toolDisplayStart}</dt><dd data-testid="tool-display-start">{part.displayStart}</dd></>) : null}
            {part.displayEnd !== undefined ? (<><dt>{labels.toolDisplayEnd}</dt><dd data-testid="tool-display-end">{part.displayEnd}</dd></>) : null}
          </dl>
        </section>
      ) : null}
      <section className="atc-modal-section" data-testid="tool-input">
        <h4>{labels.toolInput}</h4>
        {hasInput ? <JsonView value={part.input} labels={labels} testId="tool-input-json" /> : <p className="atc-modal-empty">{labels.toolNoInput}</p>}
      </section>
      <section className="atc-modal-section" data-testid="tool-output">
        <h4>{labels.toolOutput}</h4>
        {part.status === "running" ? (
          <p className="atc-modal-empty" data-testid="tool-output-pending">{labels.toolOutputPending}</p>
        ) : (
          <>
            {failed ? (
              <p className="atc-modal-error" role="alert" data-testid="tool-error">
                {part.summary ?? labels.toolFailed}
                {part.errorCode ? <code className="atc-tool-code">{part.errorCode}</code> : null}
              </p>
            ) : null}
            {part.summary && !failed ? <p className="atc-modal-summary" data-testid="tool-summary">{part.summary}</p> : null}
            {hasOutput ? <JsonView value={part.output} labels={labels} testId="tool-output-json" /> : failed ? null : <p className="atc-modal-empty">{labels.toolNoOutput}</p>}
            {part.outputTruncated ? <p className="atc-modal-warn" data-testid="tool-truncated">{labels.toolOutputTruncated}</p> : null}
          </>
        )}
      </section>
    </Modal>
  );
}
