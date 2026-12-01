// Formulario de la contraseña maestra. La contraseña vive solo en el estado de este componente: se envía con `unlock()` y se
// borra en cuanto el servidor responde (bien o mal); al cerrar el diálogo el componente se desmonta y no queda nada.
// Nunca va a localStorage, cookies ni logs, y el campo no ofrece guardarla al navegador (`autoComplete`).
import { useState, type FormEvent } from 'react';
import { isWrongMasterKey } from '../../api/client';
import { Button, Field, useToast } from '../../shared/ui';
import { errorMessage, useSecrets } from '../../state';

export function UnlockForm({ firstTime }: { firstTime: boolean }) {
  const { unlock, closeDialog } = useSecrets();
  const { show } = useToast();
  const [password, setPassword] = useState('');
  const [confirm, setConfirm] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const mismatch = firstTime && confirm !== '' && confirm !== password;
  const canSend = password !== '' && (!firstTime || password === confirm) && !busy;

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (!canSend) return;
    const sent = password;
    setBusy(true);
    setError(null);
    try {
      await unlock(sent);
      show(firstTime ? 'Contraseña maestra fijada: las claves se cifrarán con ella.' : 'Claves desbloqueadas.', 'success');
    } catch (e) {
      setError(isWrongMasterKey(e) ? 'Contraseña maestra incorrecta: no abre las claves de ningún paquete ni de la biblioteca.' : errorMessage(e));
    } finally {
      // Descartada pase lo que pase: para reintentar se vuelve a escribir.
      setPassword('');
      setConfirm('');
      setBusy(false);
    }
  };

  return (
    <form onSubmit={(e) => void submit(e)} className="pk-unlock">
      {firstTime && (
        <p role="note" className="pk-unlock__warning">
          Esta contraseña no se guarda en ningún sitio y no se puede recuperar. Si la pierdes, tendrás que volver a introducir todas las claves de API. Se pide cada vez que
          arranca el servidor.
        </p>
      )}
      <Field label={firstTime ? 'Contraseña maestra nueva' : 'Contraseña maestra'} error={error}>
        {(control) => (
          <input
            {...control}
            type="password"
            autoFocus
            autoComplete={firstTime ? 'new-password' : 'current-password'}
            value={password}
            onChange={(e) => setPassword(e.target.value)}
          />
        )}
      </Field>
      {firstTime && (
        <Field label="Repite la contraseña" error={mismatch ? 'Las contraseñas no coinciden.' : null}>
          {(control) => <input {...control} type="password" autoComplete="new-password" value={confirm} onChange={(e) => setConfirm(e.target.value)} />}
        </Field>
      )}
      <div className="pk-unlock__buttons">
        <Button onClick={closeDialog}>Cancelar</Button>
        <Button variant="primary" type="submit" busy={busy} disabled={!canSend}>
          {firstTime ? 'Fijar contraseña' : 'Desbloquear'}
        </Button>
      </div>
    </form>
  );
}
