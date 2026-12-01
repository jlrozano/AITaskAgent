// Estado del contexto inicial de la ejecución (metadatos y conversationId) y su validación.
import { useMemo, useState } from 'react';
import { parseRunContext } from './runContext';

export function useRunContext() {
  const [metadataText, setMetadataText] = useState('');
  const [conversationId, setConversationId] = useState('');
  const parsed = useMemo(() => parseRunContext(metadataText, conversationId), [metadataText, conversationId]);
  return { metadataText, conversationId, setMetadataText, setConversationId, parsed };
}

export type RunContextState = ReturnType<typeof useRunContext>;
