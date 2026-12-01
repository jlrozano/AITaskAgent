// Panel inferior de ejecución: modo (sesión | ejecución única), resumen y (steps | eventos | resultado). Solo compone; la lógica está en
// useRunController (coordinación) y useEventLogView (registro). El estado sobre los nodos lo pinta el lienzo.
import { useMemo, useState } from 'react';
import { Tabs, tabPanelProps } from '../../shared/ui';
import { allSteps } from '../../domain';
import { useWorkflow } from '../../state';
import { EventLog } from './EventLog';
import { InitialContextEditor } from './InitialContextEditor';
import { ResultViewer } from './ResultViewer';
import { RunModeSwitch, type RunMode } from './RunModeSwitch';
import { RunInputEditor } from './RunInputEditor';
import { RunSummary } from './RunSummary';
import { SessionResult } from './session/SessionResult';
import { useSessionController } from './session/useSessionController';
import { StepTable } from './StepTable';
import { SuspendedList } from './SuspendedList';
import { SuspensionPanel } from './SuspensionPanel';
import { useRunController } from './useRunController';
import './runs.css';

type RunTab = 'events' | 'steps' | 'result';
const TABS = [
  { id: 'events', label: 'Eventos' },
  { id: 'steps', label: 'Steps' },
  { id: 'result', label: 'Resultado' },
] as const;

export interface RunPanelProps {
  /** Modo con el que arranca el panel; por defecto la sesión (conversación multi-turno). */
  initialMode?: RunMode;
}

export function RunPanel({ initialMode = 'session' }: RunPanelProps = {}) {
  const controller = useRunController();
  const [mode, setMode] = useState<RunMode>(initialMode);
  const session = useSessionController(mode === 'session');
  const { selection, document } = useWorkflow();
  const knownIds = useMemo(() => new Set(allSteps(document).map(({ step }) => step.id)), [document]);
  const [tab, setTab] = useState<RunTab>(initialMode === 'session' ? 'result' : 'events');
  const changeMode = (next: RunMode) => {
    setMode(next);
    setTab(next === 'session' ? 'result' : 'events');
  };
  const single = mode === 'single';

  return (
    <div className="runs">
      <div className="runs__side">
        <RunModeSwitch value={mode} onChange={changeMode} />
        {single && <RunInputEditor controller={controller} />}
        {single && <InitialContextEditor context={controller.context} />}
        <RunSummary controller={controller} />
        {single && <SuspendedList />}
      </div>
      <div className="runs__main">
        {single && <SuspensionPanel />}
        <Tabs tabs={TABS} value={tab} onChange={setTab} label="Detalle de la ejecución" idPrefix="runs" />
        <div className="runs__tabpanel" {...tabPanelProps('runs', tab)}>
          {tab === 'events' && <EventLog events={controller.run.events} onSelectStep={controller.selectStep} />}
          {tab === 'steps' && <StepTable rows={controller.rows} selection={selection} onSelect={controller.selectStep} knownIds={knownIds} />}
          {tab === 'result' &&
            (single ? (
              <ResultViewer controller={controller} />
            ) : (
              <SessionResult session={session} runInput={controller.runInput} onShowEvents={() => setTab('events')} />
            ))}
        </div>
      </div>
    </div>
  );
}
