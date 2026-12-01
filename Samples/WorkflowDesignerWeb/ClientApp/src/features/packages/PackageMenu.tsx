// Menú de paquetes de la cabecera: abrir (con fecha), nuevo, guardar, guardar como y, en «Más», importar .zip, exportar,
// exportar YAML, renombrar, cerrar y borrar. Las acciones y diálogos viven en usePackageMenu / MenuDialogs.
import { useRef } from 'react';
import { Button } from '../../shared/ui';
import { MenuDialogs } from './MenuDialogs';
import { MoreMenu } from './MoreMenu';
import { formatUpdatedAt } from './packageNames';
import { usePackageMenu } from './usePackageMenu';
import './packages.css';

export function PackageMenu() {
  const menu = usePackageMenu();
  const { packages, current, dirty, setDialog } = menu;
  const picker = useRef<HTMLInputElement>(null);

  return (
    <div className="wf-menu" role="group" aria-label="Paquetes">
      <label className="wf-menu__select">
        <span className="visually-hidden">Paquete</span>
        <select aria-label="Paquete" value={current?.name ?? ''} onChange={(e) => e.target.value && menu.open(e.target.value)}>
          <option value="">(sin abrir)</option>
          {packages.list.map((p) => {
            const note = !p.id ? ' (no válido)' : p.problems?.some((x) => x.startsWith('duplicate-id')) ? ' (id duplicado)' : '';
            return (
              <option key={p.name} value={p.name} disabled={!p.id}>
                {p.name} · {formatUpdatedAt(p.updatedAt)}
                {note}
              </option>
            );
          })}
        </select>
      </label>
      {current?.readOnly && (
        <span className="pk-badge" title={`Otro proceso tiene abierto este paquete${current.lockedBy ? ` (${current.lockedBy})` : ''}: no se puede guardar.`}>
          Solo lectura
        </span>
      )}
      <Button size="sm" onClick={menu.askNew}>
        Nuevo
      </Button>
      <Button
        size="sm"
        variant={dirty ? 'primary' : 'secondary'}
        onClick={() => void menu.save()}
        busy={packages.saving}
        disabled={current === null || current.readOnly}
        title="Guardar (Ctrl+S)"
      >
        Guardar{dirty && <span aria-hidden="true"> ●</span>}
      </Button>
      <Button size="sm" onClick={() => setDialog({ kind: 'saveAs' })} disabled={current === null}>
        Guardar como…
      </Button>
      <MoreMenu
        label="Más"
        items={[
          { label: 'Nuevo desde configuración…', onSelect: menu.askNewFromConfig },
          { label: 'Importar .zip…', onSelect: () => picker.current?.click() },
          { label: 'Exportar paquete (.zip)', onSelect: () => menu.exportZip('keep'), disabled: current === null },
          { label: 'Exportar sin claves…', onSelect: () => menu.exportZip('strip'), disabled: current === null },
          { label: 'Exportar YAML', onSelect: menu.exportYaml, disabled: current === null },
          { label: 'Renombrar…', onSelect: () => setDialog({ kind: 'rename' }), disabled: current === null || current.readOnly },
          { label: 'Cerrar paquete', onSelect: menu.closePackage, disabled: current === null },
          { label: 'Borrar paquete…', onSelect: () => setDialog({ kind: 'delete' }), disabled: current === null, danger: true },
        ]}
      />
      <input
        ref={picker}
        type="file"
        accept=".zip,application/zip"
        className="visually-hidden"
        tabIndex={-1}
        aria-label="Elegir un paquete .zip"
        onChange={(e) => {
          const file = e.target.files?.[0];
          e.target.value = '';
          if (file) menu.askImport(file);
        }}
      />
      <MenuDialogs menu={menu} />
    </div>
  );
}
