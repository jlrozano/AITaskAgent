// «Nuevo desde configuración» (RF-13): un paquete vacío que empieza con la configuración de una de la biblioteca.
import { useState } from 'react';
import { Field } from '../../shared/ui';
import { useLibraryConfigs } from '../../state';
import { NameDialog } from './NameDialog';

export function NewFromConfigDialog({ existing, onConfirm, onClose }: { existing: readonly string[]; onConfirm: (name: string, config: string) => void; onClose: () => void }) {
  const { items, loading, error } = useLibraryConfigs();
  const [config, setConfig] = useState('');
  const chosen = config || items[0]?.name || '';
  return (
    <NameDialog
      title="Nuevo paquete desde configuración"
      initial=""
      existing={existing}
      confirmLabel="Crear"
      blocked={chosen === ''}
      onClose={onClose}
      onConfirm={(name) => onConfirm(name, chosen)}
      extra={
        <Field label="Configuración de la biblioteca" error={error} hint={!loading && !error && items.length === 0 ? 'La biblioteca no tiene configuraciones: guarda una desde la vista Configuración.' : 'Se copia al paquete nuevo; cambiarla después no afecta a la biblioteca.'}>
          {(control) => (
            <select {...control} value={chosen} onChange={(e) => setConfig(e.target.value)} disabled={items.length === 0}>
              {items.map((item) => (
                <option key={item.name} value={item.name}>
                  {item.name}
                  {item.hasSecrets ? ' (con claves)' : ''}
                </option>
              ))}
            </select>
          )}
        </Field>
      }
    />
  );
}
