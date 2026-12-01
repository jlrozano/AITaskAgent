// Diálogos del menú de paquetes según el estado de `usePackageMenu`.
import { ConfirmDialog, VariablesDialog } from '../../shared/ui';
import { importNameFor } from '../../state';
import { NameDialog } from './NameDialog';
import { NewFromConfigDialog } from './NewFromConfigDialog';
import type { PackageMenuController } from './usePackageMenu';

export function MenuDialogs({ menu }: { menu: PackageMenuController }) {
  const { dialog, close, names, current } = menu;
  if (!dialog) return null;
  const others = names.filter((n) => n !== current?.name);
  switch (dialog.kind) {
    case 'discard':
      return (
        <ConfirmDialog
          title="Cambios sin guardar"
          confirmLabel="Descartar cambios"
          danger
          onClose={close}
          onConfirm={() => {
            close();
            dialog.proceed();
          }}
        >
          <p>El paquete abierto tiene cambios sin guardar. Si continúas, se perderán.</p>
        </ConfirmDialog>
      );
    case 'new':
      return <NameDialog title="Nuevo paquete" initial="" existing={names} confirmLabel="Crear" onClose={close} onConfirm={menu.create} />;
    case 'newFromConfig':
      return <NewFromConfigDialog existing={names} onClose={close} onConfirm={menu.createFromConfig} />;
    case 'saveAs':
      return <NameDialog title="Guardar como" initial="" existing={names} confirmLabel="Guardar" onClose={close} onConfirm={menu.saveAs} />;
    case 'rename':
      return <NameDialog title="Renombrar paquete" initial={current?.name ?? ''} existing={others} confirmLabel="Renombrar" onClose={close} onConfirm={menu.rename} />;
    case 'import':
      return (
        <NameDialog
          title="Importar paquete"
          initial={importNameFor(dialog.file.name)}
          existing={names}
          confirmLabel="Importar"
          hint="Nombre con el que se guardará en el workspace. Un paquete ajeno pedirá confianza antes de ejecutarse."
          onClose={close}
          onConfirm={menu.importZip}
        />
      );
    case 'delete':
      return (
        <ConfirmDialog title="Borrar paquete" confirmLabel="Borrar" danger onClose={close} onConfirm={menu.remove}>
          <p>¿Borrar «{current?.name}» del workspace? Se borra el .zip y no se puede deshacer; sus sesiones quedarán huérfanas.</p>
        </ConfirmDialog>
      );
    case 'newId':
      return (
        <ConfirmDialog title="Id duplicado" confirmLabel="Asignar un id nuevo" onClose={close} onConfirm={() => menu.assignNewId(dialog.name)}>
          <p>
            «{dialog.name}» tiene el mismo id que otro paquete (una copia hecha a mano), y las sesiones y ejecuciones suspendidas se enlazan por id. Para
            abrirlo hay que asignarle un id nuevo a esta copia; el otro paquete no cambia.
          </p>
        </ConfirmDialog>
      );
    case 'variables':
      return <VariablesDialog names={dialog.names} onClose={close} />;
  }
}
