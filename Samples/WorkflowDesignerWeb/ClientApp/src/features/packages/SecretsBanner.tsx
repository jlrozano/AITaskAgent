// Aviso no modal «Claves bloqueadas · Desbloquear» (§5.4): hay claves `enc:v2` y el servidor no tiene la contraseña maestra.
import { Button } from '../../shared/ui';
import { useSecrets } from '../../state';

export function SecretsBanner() {
  const { locked, openDialog } = useSecrets();
  if (!locked) return null;
  return (
    <div className="pk-banner" role="region" aria-label="Claves bloqueadas">
      <span>
        <strong>Claves bloqueadas</strong> · hay paquetes con claves cifradas y el servidor no tiene la contraseña maestra: no se podrán ejecutar los workflows con steps LLM.
      </span>
      <Button size="sm" variant="primary" onClick={() => openDialog()}>
        Desbloquear
      </Button>
    </div>
  );
}
