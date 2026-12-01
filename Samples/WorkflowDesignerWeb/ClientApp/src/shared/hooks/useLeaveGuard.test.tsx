import { renderHook } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { confirmLeave, useLeaveGuard } from './useLeaveGuard';

afterEach(() => vi.restoreAllMocks());

const beforeUnload = () => {
  const event = new Event('beforeunload', { cancelable: true });
  window.dispatchEvent(event);
  return event.defaultPrevented;
};

describe('useLeaveGuard', () => {
  it('con aviso pendiente pregunta al navegar y frena el cierre de la pestaña; sin él, ninguna de las dos', () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    const { rerender } = renderHook(({ message }) => useLeaveGuard(message), { initialProps: { message: null as string | null } });
    expect(confirmLeave()).toBe(true);
    expect(beforeUnload()).toBe(false);
    rerender({ message: 'Hay cambios.' });
    expect(confirmLeave()).toBe(false);
    expect(confirm).toHaveBeenCalledWith('Hay cambios.');
    expect(beforeUnload()).toBe(true);
  });

  it('con { navigation: false } solo avisa al cerrar o recargar, no al cambiar de vista', () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    renderHook(() => useLeaveGuard('Hay cambios.', { navigation: false }));
    expect(confirmLeave()).toBe(true);
    expect(confirm).not.toHaveBeenCalled();
    expect(beforeUnload()).toBe(true);
  });

  it('al desmontarse deja de avisar', () => {
    const { unmount } = renderHook(() => useLeaveGuard('Hay cambios.'));
    unmount();
    expect(beforeUnload()).toBe(false);
  });
});
