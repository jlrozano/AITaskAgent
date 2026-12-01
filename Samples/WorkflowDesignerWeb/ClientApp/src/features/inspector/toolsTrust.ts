// Contexto de confianza de las tools para los campos: con el paquete sin confiar la lista llega vacía y el selector lo explica y ofrece «Confiar…».
import { useMemo } from 'react';
import { usePackages, useTools } from '../../state';
import type { ToolsTrust } from './fields/types';

export function useToolsTrust(): ToolsTrust | undefined {
  const { trustRequired, trustMessage } = useTools();
  const { ensureTrusted } = usePackages();
  return useMemo(() => (trustRequired ? { message: trustMessage, onTrust: () => void ensureTrusted() } : undefined), [trustRequired, trustMessage, ensureTrusted]);
}
