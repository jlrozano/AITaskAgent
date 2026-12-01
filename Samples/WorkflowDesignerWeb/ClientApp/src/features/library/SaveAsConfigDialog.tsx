// «Guardar como configuración» (RF-10): la configuración del paquete abierto pasa a la biblioteca, con sus claves cifradas
// o sin ellas (cada clave se cambia por una variable `${WD_…}` y se lista lo que habrá que definir).
import { useState } from 'react';
import type { SecretsMode } from '../../api/types';
import { validateName } from '../../domain';
import { Button, Dialog, NameDialog, useToast } from '../../shared/ui';
import { errorMessage, useApi, useLibraryConfigs, usePackages, useSecrets } from '../../state';
import { referencedVariables } from './libraryModel';

export function SaveAsConfigDialog({ onClose }: { onClose: () => void }) {
  const api = useApi();
  const { current, flushDrafts } = usePackages();
  const { withUnlock } = useSecrets();
  const { show } = useToast();
  const { items } = useLibraryConfigs();
  const [secrets, setSecrets] = useState<SecretsMode>('keep');
  const [busy, setBusy] = useState(false);
  const [saved, setSaved] = useState<{ name: string; variables: string[] } | null>(null);

  const save = async (name: string) => {
    if (!current) return;
    setBusy(true);
    try {
      // La configuración que se copia es la de la copia de trabajo: antes se envían los borradores del panel.
      if (!(await flushDrafts())) {
        show('Corrige y guarda antes los cambios de la configuración.', 'error');
        return;
      }
      const item = await withUnlock(() => api.createLibraryConfig({ name, fromPackage: current.id, secrets }));
      // El servidor no lista las variables al guardar «sin claves»: se leen de la configuración que quedó guardada.
      const variables = secrets === 'strip' ? referencedVariables(await api.getLibraryConfig(item.name)) : [];
      setSaved({ name: item.name, variables });
      show(`Configuración «${name}» guardada en la biblioteca.`, 'success');
    } catch (e) {
      show(errorMessage(e), 'error');
    } finally {
      setBusy(false);
    }
  };

  if (saved) {
    const variables = saved.variables;
    return (
      <Dialog
        open
        title={`«${saved.name}» guardada`}
        onClose={onClose}
        footer={
          <Button variant="primary" onClick={onClose}>
            Entendido
          </Button>
        }
      >
        {secrets === 'strip' ? (
          <>
            <p>Se guardó sin claves: cada una se cambió por una variable de entorno. Quien use la configuración tendrá que definir las variables que referencia:</p>
            {variables.length > 0 ? (
              <ul aria-label="Variables a definir">
                {variables.map((v) => (
                  <li key={v}>
                    <code>{v}</code>
                  </li>
                ))}
              </ul>
            ) : (
              <p className="muted">La configuración no referencia ninguna variable (no tenía claves).</p>
            )}
          </>
        ) : (
          <p>Se guardó con las claves cifradas. Para usarlas en otro equipo hará falta la misma contraseña maestra.</p>
        )}
      </Dialog>
    );
  }

  return (
    <NameDialog
      title="Guardar como configuración"
      label="Nombre de la configuración"
      initial=""
      validate={(name) => validateName(name, items.map((i) => i.name), 'una configuración llamada')}
      confirmLabel="Guardar"
      hint="Se guarda en la biblioteca del workspace; después, aplicarla a un paquete es siempre una copia."
      busy={busy}
      onClose={onClose}
      onConfirm={(name) => void save(name)}
      extra={
        <fieldset className="lib-apply">
          <legend>Claves de API</legend>
          <label className="lib-apply__mode">
            <input type="radio" name="save-config-secrets" checked={secrets === 'keep'} onChange={() => setSecrets('keep')} />
            <span>Con claves (cifradas)</span>
            <small>Se copian cifradas; solo sirven con la misma contraseña maestra.</small>
          </label>
          <label className="lib-apply__mode">
            <input type="radio" name="save-config-secrets" checked={secrets === 'strip'} onChange={() => setSecrets('strip')} />
            <span>Sin claves</span>
            <small>Cada clave se cambia por una variable de entorno y se lista cuál.</small>
          </label>
        </fieldset>
      }
    />
  );
}
