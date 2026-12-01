// Aviso de migración: si el workspace trae el formato antiguo (environment.json y workflows/*.yaml), se ofrece
// convertirlo a paquetes (especificación §11). Primero se pide un informe sin escribir (`dryRun`); migrar lo escribe.
import { useCallback, useEffect, useState } from 'react';
import type { MigrationReportDto } from '../../api/types';
import { Button, Dialog } from '../../shared/ui';
import { errorMessage, useApi, usePackages } from '../../state';

/** Pide el informe de simulación al arrancar. Un servidor sin la ruta (o que falla) simplemente no ofrece migrar. */
export function useMigration() {
  const api = useApi();
  const { refresh } = usePackages();
  const [report, setReport] = useState<MigrationReportDto | null>(null);
  const [result, setResult] = useState<MigrationReportDto | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let alive = true;
    api.migrateWorkspace(true).then(
      (r) => alive && setReport(r.needed ? r : null),
      () => undefined,
    );
    return () => {
      alive = false;
    };
  }, [api]);

  /** `true` si migró (el informe queda en `result`). */
  const migrate = useCallback(async (): Promise<boolean> => {
    setBusy(true);
    setError(null);
    try {
      const done = await api.migrateWorkspace(false);
      setResult(done);
      setReport(null);
      await refresh();
      return true;
    } catch (e) {
      setError(errorMessage(e));
      return false;
    } finally {
      setBusy(false);
    }
  }, [api, refresh]);

  return { report, result, busy, error, migrate, clearResult: () => setResult(null) };
}

function ReportList({ report }: { report: MigrationReportDto }) {
  const packages = report.packages ?? [];
  return (
    <>
      <p>{packages.length === 0 ? 'No hay workflows que convertir.' : `${packages.length} ${packages.length === 1 ? 'workflow se convierte' : 'workflows se convierten'} en paquete:`}</p>
      {packages.length > 0 && (
        <ul>
          {packages.map((p) => (
            <li key={p.name}>
              <strong>{p.name}</strong>
              {p.missingSchemas && p.missingSchemas.length > 0 && ` (schemas que faltan: ${p.missingSchemas.join(', ')})`}
            </li>
          ))}
        </ul>
      )}
      {(report.encryptedKeysPending ?? 0) > 0 && <p>{report.encryptedKeysPending} claves cifradas con el formato antiguo siguen funcionando en este equipo; habrá que recifrarlas.</p>}
      {(report.warnings ?? []).length > 0 && (
        <>
          <h3>Avisos</h3>
          <ul>
            {report.warnings!.map((w) => (
              <li key={w}>{w}</li>
            ))}
          </ul>
        </>
      )}
      {(report.errors ?? []).length > 0 && (
        <>
          <h3>Errores</h3>
          <ul role="alert">
            {report.errors!.map((w) => (
              <li key={w}>{w}</li>
            ))}
          </ul>
        </>
      )}
    </>
  );
}

export function MigrationBanner() {
  const { report, result, busy, error, migrate, clearResult } = useMigration();
  const [reviewing, setReviewing] = useState(false);
  const [dismissed, setDismissed] = useState(false);

  return (
    <>
      {report && !dismissed && (
        <div className="pk-banner" role="status">
          <span>
            Este workspace usa el formato antiguo (<code>environment.json</code> y workflows <code>.yaml</code>). Conviértelo a paquetes .zip para poder abrirlos aquí.
          </span>
          <Button size="sm" variant="primary" onClick={() => setReviewing(true)}>
            Revisar y migrar…
          </Button>
          <Button size="sm" variant="ghost" onClick={() => setDismissed(true)}>
            Ahora no
          </Button>
        </div>
      )}
      <Dialog
        open={reviewing && report !== null}
        title="Migrar el workspace a paquetes"
        onClose={() => setReviewing(false)}
        footer={
          <>
            <Button onClick={() => setReviewing(false)}>Cancelar</Button>
            <Button
              variant="primary"
              busy={busy}
              onClick={() => {
                void migrate().then((ok) => ok && setReviewing(false));
              }}
            >
              Migrar ahora
            </Button>
          </>
        }
      >
        {report && <ReportList report={report} />}
        <p className="muted">Los ficheros originales no se borran: se mueven a la carpeta <code>legacy/</code> del workspace.</p>
        {error && <p role="alert">{error}</p>}
      </Dialog>
      <Dialog
        open={result !== null}
        title="Migración terminada"
        onClose={clearResult}
        footer={
          <Button variant="primary" onClick={clearResult}>
            Cerrar
          </Button>
        }
      >
        {result && <ReportList report={result} />}
      </Dialog>
    </>
  );
}
