// Red de seguridad de una vista o panel: si un hijo lanza al renderizar (o falla la carga de su módulo perezoso), se
// muestra el mensaje con «Reintentar» en lugar de dejar toda la aplicación en blanco. Los errores se registran en consola.
import { Component, type ErrorInfo, type ReactNode } from 'react';

export interface ErrorBoundaryProps {
  /** Nombre de la vista o panel, para el mensaje y el registro. */
  label: string;
  /** Se llama al pulsar «Reintentar», antes de volver a pintar a los hijos (p. ej. para recrear un `lazy`). */
  onRetry?: () => void;
  children: ReactNode;
}

interface State {
  error: Error | null;
}

export class ErrorBoundary extends Component<ErrorBoundaryProps, State> {
  override state: State = { error: null };

  static getDerivedStateFromError(error: unknown): State {
    return { error: error instanceof Error ? error : new Error(String(error)) };
  }

  override componentDidCatch(error: Error, info: ErrorInfo) {
    console.error(`[ErrorBoundary] «${this.props.label}» ha fallado:`, error, info.componentStack);
  }

  private retry = () => {
    this.props.onRetry?.();
    this.setState({ error: null });
  };

  override render() {
    const { error } = this.state;
    if (!error) return this.props.children;
    return (
      <div className="ui-error-boundary" role="alert">
        <p className="ui-error-boundary__title">«{this.props.label}» ha fallado</p>
        <p className="ui-error-boundary__message">{error.message || String(error)}</p>
        <button type="button" className="ui-button ui-button--primary ui-button--md" onClick={this.retry}>
          Reintentar
        </button>
      </div>
    );
  }
}
