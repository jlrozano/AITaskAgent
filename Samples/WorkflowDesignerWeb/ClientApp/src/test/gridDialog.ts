// Ayudas de test para las propiedades complejas de la rejilla, que se editan en un diálogo («…» o doble clic en la fila).
import { act, screen, within } from '@testing-library/react';
import type userEvent from '@testing-library/user-event';

type User = ReturnType<typeof userEvent.setup>;

/** Abre el diálogo de la propiedad `name` con su botón «…» y devuelve el elemento del diálogo. */
export async function openEditor(user: User, name: string): Promise<HTMLElement> {
  await user.click(await screen.findByRole('button', { name: `Editar ${name}` }));
  return screen.getByRole('dialog');
}

/** Aceptar del diálogo abierto. */
export async function acceptEditor(user: User): Promise<void> {
  await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Aceptar' }));
}

/** Cancelar del diálogo abierto. */
export async function cancelEditor(user: User): Promise<void> {
  await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancelar' }));
}

/** Esc sobre un `<dialog>`: el navegador lanza `cancel`; jsdom no lo hace con la tecla. */
export function pressEscape(dialog: HTMLElement): void {
  act(() => void dialog.dispatchEvent(new Event('cancel', { cancelable: true })));
}

/** Edita una propiedad compleja: abre su diálogo, deja que `edit` actúe sobre él y acepta. */
export async function editInDialog(user: User, name: string, edit: (dialog: HTMLElement) => Promise<void> | void): Promise<void> {
  const dialog = await openEditor(user, name);
  await edit(dialog);
  await acceptEditor(user);
}
