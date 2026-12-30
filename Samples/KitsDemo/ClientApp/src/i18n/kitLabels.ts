// Texts for the two kits. Both default to English and export their Spanish set (`labelsEs`, typed with the kit's own
// `Labels`): the demo passes the Spanish set when the UI is in Spanish and the English default otherwise.
import { defaultLabels as chatEn, labelsEs as chatEs, type Labels as ChatLabels } from "@jlrozano/aitaskagent-chat";
import { defaultLabels as llmConfigEn, labelsEs as llmConfigEs, type Labels as LlmConfigLabels } from "@jlrozano/aitaskagent-llm-config";
import type { Lang } from "./index.ts";

/** `@jlrozano/aitaskagent-chat` texts for the UI language: the kit's Spanish set in Spanish, its English default otherwise. */
export const chatLabelsFor = (lang: Lang): ChatLabels => (lang === "es" ? chatEs : chatEn);

/** `@jlrozano/aitaskagent-llm-config` texts for the UI language: the kit's Spanish set in Spanish, its English default otherwise. */
export const llmConfigLabelsFor = (lang: Lang): Readonly<LlmConfigLabels> => (lang === "es" ? llmConfigEs : llmConfigEn);
