// Autoscroll al final de una lista que crece, con pausa mientras el usuario está más arriba («Ir al final» lo retoma).
import { useCallback, useLayoutEffect, useRef, useState, type DependencyList } from 'react';

const NEAR_PX = 48;

export function useStickToBottom<T extends HTMLElement>(deps: DependencyList) {
  const ref = useRef<T>(null);
  const pinned = useRef(true);
  const [atBottom, setAtBottom] = useState(true);

  const onScroll = useCallback(() => {
    const el = ref.current;
    if (!el) return;
    const near = el.scrollHeight - el.scrollTop - el.clientHeight < NEAR_PX;
    pinned.current = near;
    setAtBottom(near);
  }, []);

  // eslint-disable-next-line react-hooks/exhaustive-deps
  useLayoutEffect(() => {
    const el = ref.current;
    if (el && pinned.current) el.scrollTop = el.scrollHeight;
  }, deps);

  const toEnd = useCallback(() => {
    const el = ref.current;
    pinned.current = true;
    setAtBottom(true);
    if (el) el.scrollTop = el.scrollHeight;
  }, []);

  return { ref, atBottom, onScroll, toEnd };
}
