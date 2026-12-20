// One small set of inline SVG icons (16px, 1.5 stroke, currentColor): no icon library, no emoji. Decorative: the text next to them says the same.
import type { ReactNode } from "react";

function Icon({ children, size = 16 }: { children: ReactNode; size?: number }) {
  return (
    <svg className="kd-icon" viewBox="0 0 16 16" width={size} height={size} aria-hidden="true" focusable="false" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round">
      {children}
    </svg>
  );
}

export const IconChat = () => <Icon><path d="M2.5 3.5h11v7h-6l-3 2.5v-2.5h-2z" /></Icon>;
export const IconSliders = () => <Icon><path d="M2.5 4.5h6M11.5 4.5h2M2.5 11.5h2M7.5 11.5h6" /><circle cx="10" cy="4.5" r="1.5" /><circle cx="6" cy="11.5" r="1.5" /></Icon>;
export const IconAgents = () => <Icon><circle cx="8" cy="3.5" r="1.75" /><circle cx="3.5" cy="12" r="1.75" /><circle cx="12.5" cy="12" r="1.75" /><path d="M7 5l-2.5 5.2M9 5l2.5 5.2" /></Icon>;
export const IconStop = () => <Icon><rect x="3.5" y="3.5" width="9" height="9" rx="1.5" fill="currentColor" stroke="none" /></Icon>;
export const IconPlus = () => <Icon><path d="M8 3v10M3 8h10" /></Icon>;
export const IconReset = () => <Icon><path d="M3 8a5 5 0 1 0 1.6-3.7M3 2.5v3h3" /></Icon>;
/** Collapse the side panel (points to the right, where it goes) and expand it (points to the left). */
export const IconPanelClose = () => <Icon><rect x="2.5" y="3" width="11" height="10" rx="1.5" /><path d="M10 3v10" /></Icon>;
export const IconPanelOpen = () => <Icon><rect x="2.5" y="3" width="11" height="10" rx="1.5" /><path d="M10 3v10M5.5 6.5L7 8l-1.5 1.5" /></Icon>;
export const IconClose = () => <Icon size={14}><path d="M4 4l8 8M12 4l-8 8" /></Icon>;
export const IconTrash = () => <Icon size={14}><path d="M3 4.5h10M6.5 4.5V3h3v1.5M4.5 4.5l.6 8.5h5.8l.6-8.5M7 7v4M9 7v4" /></Icon>;
