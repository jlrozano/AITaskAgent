import { useId, type ReactNode } from 'react';

export interface PanelProps {
  title: ReactNode;
  /** Botones o controles a la derecha de la cabecera. */
  actions?: ReactNode;
  children: ReactNode;
  className?: string;
  /** Sin relleno en el cuerpo (lienzos, tablas a sangre). */
  flush?: boolean;
}

/** Región con cabecera; el título da nombre accesible a la región. */
export function Panel({ title, actions, children, className, flush = false }: PanelProps) {
  const titleId = useId();
  return (
    <section className={['ui-panel', className].filter(Boolean).join(' ')} aria-labelledby={titleId}>
      <header className="ui-panel__header">
        <h2 id={titleId} className="ui-panel__title">
          {title}
        </h2>
        {actions && <div className="ui-panel__actions">{actions}</div>}
      </header>
      <div className={flush ? 'ui-panel__body ui-panel__body--flush' : 'ui-panel__body'}>{children}</div>
    </section>
  );
}
