// El flujo de instalación de plugins en dos pasos (mostrar, confiar) y la baja, con su estado de pantalla: la revisión abierta, el
// resultado, el fallo y lo que el servidor rechazó. Lo posee la vista «Plugins instalados»; el diálogo de «Añadir plugin…» lo arranca.
import { useCallback, useState } from 'react';
import { ApiError } from '../../api/client';
import type { InstallPluginRequest, InstallPluginResult, LoadReportDto, PluginDto, TrustRequestDto } from '../../api/types';
import { useToast } from '../../shared/ui';
import { errorMessage, usePlugins } from '../../state';
import { approvalRequest, shortHash } from './pluginModel';

export interface Review {
  pending: TrustRequestDto;
  /** Aviso cuando lo aprobado ya no valía (409 `trust_stale`); null = primera revisión. */
  stale: string | null;
}

export interface Failure {
  message: string;
  report?: LoadReportDto;
}

const STALE_TEXT = 'Lo que ibas a aprobar no coincide con lo que el servidor tiene ahora (cambió, o la revisión caducó).';

/** El servidor instalaría otro contenido con el id y la versión del `.nupkg` subido. */
export function notTheUploadedFile(pending: TrustRequestDto, uploaded: string): string {
  return (
    `Lo que se instalaría como ${pending.id} ${pending.version} (${shortHash(pending.sha512)}) no es el archivo que subiste (${shortHash(uploaded)}): ` +
    'ya hay un paquete con ese id y esa versión y otro contenido (instalado o en la caché de NuGet). Sube el paquete con otra versión, o quita el plugin y borra esa copia de la caché.'
  );
}

export function usePluginFlow() {
  const { install, remove, rescan } = usePlugins();
  const { show } = useToast();
  const [busy, setBusy] = useState(false);
  const [formProblems, setFormProblems] = useState<string[]>([]);
  const [failure, setFailure] = useState<Failure | null>(null);
  const [review, setReview] = useState<Review | null>(null);
  const [reviewError, setReviewError] = useState<string | null>(null);
  const [result, setResult] = useState<{ report: LoadReportDto; restartRequired: boolean } | null>(null);
  const [removing, setRemoving] = useState<PluginDto | null>(null);

  /** Lo que el servidor contestó a un paso de la instalación. */
  const handle = useCallback(
    (outcome: InstallPluginResult) => {
      setReviewError(null);
      switch (outcome.kind) {
        case 'installed':
          setReview(null);
          setFailure(null);
          setResult({ report: outcome.report, restartRequired: outcome.restartRequired });
          show(`Plugin ${outcome.report.id} ${outcome.report.version} instalado.`, 'success');
          break;
        case 'pending':
          setReview({ pending: outcome.pending, stale: null });
          break;
        case 'stale':
          // Lo aprobado no era lo mostrado (o caducó): nunca se instala a ciegas; se enseña lo de ahora y se vuelve a pedir.
          setReview({ pending: outcome.pending, stale: STALE_TEXT });
          break;
        case 'failed':
          setReview(null);
          setFailure({ message: outcome.message, report: outcome.report });
          break;
      }
    },
    [show],
  );

  const fail = useCallback((e: unknown, inDialog: boolean) => {
    if (e instanceof ApiError && e.code === 'invalid_plugin') {
      setReview(null);
      setFormProblems(e.body.problems ?? [e.message]);
    } else if (inDialog) setReviewError(errorMessage(e));
    else setFailure({ message: errorMessage(e) });
  }, []);

  /**
   * El primer paso (o el único, si el servidor ya conocía lo aprobado): muestra qué se cargaría. Con `expectedSha512` (el hash del `.nupkg`
   * que se acaba de subir), lo que el servidor propone instalar tiene que ser ese archivo: si es otro contenido con el mismo id y versión (uno
   * ya instalado o en la caché), no se ofrece confiar en él y se explica qué hacer.
   */
  const start = useCallback(
    async (request: InstallPluginRequest, expectedSha512?: string) => {
      setFormProblems([]);
      setFailure(null);
      setResult(null);
      setBusy(true);
      try {
        const outcome = await install(request);
        if (expectedSha512 && (outcome.kind === 'pending' || outcome.kind === 'stale') && outcome.pending.sha512 !== expectedSha512) {
          setReview(null);
          setFailure({ message: notTheUploadedFile(outcome.pending, expectedSha512) });
        } else {
          handle(outcome);
        }
      } catch (e) {
        fail(e, false);
      } finally {
        setBusy(false);
      }
    },
    [install, handle, fail],
  );

  /** Se aprueba exactamente lo que se enseñó. */
  const trust = useCallback(async () => {
    if (!review) return;
    setBusy(true);
    setReviewError(null);
    try {
      handle(await install(approvalRequest(review.pending)));
    } catch (e) {
      fail(e, true);
    } finally {
      setBusy(false);
    }
  }, [review, install, handle, fail]);

  const confirmRemove = useCallback(async () => {
    const target = removing;
    if (!target) return;
    setRemoving(null);
    setBusy(true);
    try {
      const outcome = await remove(target.id);
      setResult(null);
      setFailure(null);
      show(
        outcome.restartRequired ? `«${target.id}» quitado; reinicia el backend para que sus steps dejen de cargarse.` : `«${target.id}» quitado.`,
        outcome.restartRequired ? 'warning' : 'success',
      );
    } catch (e) {
      setFailure({ message: errorMessage(e) });
    } finally {
      setBusy(false);
    }
  }, [removing, remove, show]);

  const doRescan = useCallback(async () => {
    setBusy(true);
    setFailure(null);
    try {
      await rescan();
      show('Carpetas de plugins revisadas.', 'success');
    } catch (e) {
      setFailure({ message: errorMessage(e) });
    } finally {
      setBusy(false);
    }
  }, [rescan, show]);

  return {
    busy,
    formProblems,
    failure,
    review,
    reviewError,
    result,
    removing,
    start,
    trust,
    confirmRemove,
    rescan: doRescan,
    openReview: (pending: TrustRequestDto) => setReview({ pending, stale: null }),
    cancelReview: () => {
      setReview(null);
      setReviewError(null);
    },
    askRemove: setRemoving,
    closeResult: () => setResult(null),
  };
}

export type PluginFlow = ReturnType<typeof usePluginFlow>;
