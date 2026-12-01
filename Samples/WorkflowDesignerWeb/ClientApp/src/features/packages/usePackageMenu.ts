// Acciones del menú de paquetes (abrir, nuevo, importar, guardar como, renombrar, cerrar, borrar, exportar) y su diálogo
// activo. Abrir, crear, importar y cerrar piden confirmación si hay cambios sin guardar; el aviso al cerrar la pestaña
// va aparte (PackagesProvider).
import { useCallback, useState } from 'react';
import { formatHash, parseHash } from '../../shared/hooks/useHashRoute';
import { downloadBlob, downloadText } from '../../shared/download';
import { useToast } from '../../shared/ui';
import { errorMessage, usePackages } from '../../state';
import type { SecretsMode } from '../../api/types';
import { useSavePackage } from './useSavePackage';

export type MenuDialog =
  | { kind: 'new' }
  /** Paquete nuevo que empieza con una configuración de la biblioteca (RF-13). */
  | { kind: 'newFromConfig' }
  | { kind: 'saveAs' }
  | { kind: 'rename' }
  | { kind: 'import'; file: File }
  | { kind: 'delete' }
  /** Una copia hecha a mano comparte id con otro paquete: hay que darle uno nuevo para abrirla. */
  | { kind: 'newId'; name: string }
  | { kind: 'discard'; proceed: () => void }
  /** Variables de entorno que el destinatario de un paquete exportado sin claves debe definir. */
  | { kind: 'variables'; names: string[] };

/** Tras cerrar o borrar, la URL deja de nombrar el paquete (la vista se conserva). */
function leavePackageInHash(): void {
  window.location.hash = formatHash({ view: parseHash(window.location.hash).view, package: null });
}

export function usePackageMenu() {
  const packages = usePackages();
  const { current, dirty } = packages;
  const { show } = useToast();
  const save = useSavePackage();
  const [dialog, setDialog] = useState<MenuDialog | null>(null);

  const names = packages.list.map((p) => p.name);
  const close = useCallback(() => setDialog(null), []);
  const fail = useCallback((e: unknown) => show(errorMessage(e), 'error'), [show]);
  const guarded = useCallback((proceed: () => void) => (dirty ? setDialog({ kind: 'discard', proceed }) : proceed()), [dirty]);

  const open = (name: string) => {
    const entry = packages.list.find((p) => p.name === name);
    if (entry?.problems?.some((p) => p.startsWith('duplicate-id'))) return setDialog({ kind: 'newId', name });
    guarded(() => void packages.open(name).catch(fail));
  };

  const assignNewId = (name: string) => {
    close();
    packages
      .assignNewId(name)
      .then(() => guarded(() => void packages.open(name, { fresh: true }).catch(fail)))
      .catch(fail);
  };
  const askNew = () => guarded(() => setDialog({ kind: 'new' }));
  const askNewFromConfig = () => guarded(() => setDialog({ kind: 'newFromConfig' }));
  const askImport = (file: File) => guarded(() => setDialog({ kind: 'import', file }));

  const create = (name: string) => {
    close();
    packages.create(name).then(() => show(`«${name}» creado.`, 'success'), fail);
  };

  const createFromConfig = (name: string, config: string) => {
    close();
    packages.create(name, config).then(() => show(`«${name}» creado con la configuración «${config}».`, 'success'), fail);
  };

  const importZip = (name: string) => {
    const file = dialog?.kind === 'import' ? dialog.file : null;
    close();
    if (file) packages.importZip(file, name).then(() => show(`«${name}» importado.`, 'success'), fail);
  };

  const saveAs = (name: string) => {
    close();
    packages.saveAs(name).then(() => show(`Guardado como «${name}».`, 'success'), fail);
  };

  const rename = (name: string) => {
    close();
    packages.rename(name).then(() => show(`Renombrado a «${name}».`, 'success'), fail);
  };

  const closePackage = () =>
    guarded(() =>
      packages.close().then(() => {
        leavePackageInHash();
      }, fail),
    );

  const remove = () => {
    close();
    const name = current?.name;
    packages.remove().then(() => {
      leavePackageInHash();
      show(`«${name}» borrado.`, 'success');
    }, fail);
  };

  const exportZip = (secrets: SecretsMode) => {
    packages.exportZip(secrets).then(({ blob, fileName, requiredVariables }) => {
      if (!downloadBlob(fileName, blob)) return show('No se pudo descargar.', 'error');
      if (requiredVariables.length > 0) setDialog({ kind: 'variables', names: requiredVariables });
      else if (secrets === 'strip') show('Exportado sin claves: el paquete no tenía ninguna que quitar.', 'info');
      else show(dirty ? 'Exportada la versión guardada: los cambios sin guardar no están incluidos.' : `«${fileName}» exportado.`, dirty ? 'warning' : 'success');
    }, fail);
  };

  const exportYaml = () => {
    packages.exportYaml().then(({ fileName, yaml }) => {
      if (!downloadText(fileName, yaml)) show('No se pudo descargar.', 'error');
    }, fail);
  };

  return { packages, current, dirty, names, dialog, setDialog, close, open, assignNewId, askNew, askNewFromConfig, askImport, create, createFromConfig, importZip, save, saveAs, rename, closePackage, remove, exportZip, exportYaml };
}

export type PackageMenuController = ReturnType<typeof usePackageMenu>;
