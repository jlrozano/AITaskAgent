// UI texts. English by default (`defaultLabels`); `labelsEs` is the Spanish set. A host passes a partial or whole set as
// `labels` (view, `ChatClientOptions.labels`, `client.setLabels`): `labels={labelsEs}` switches the kit to Spanish.
export interface Labels {
  placeholder: string;
  send: string;
  stop: string;
  thinking: string;
  toolRunning: string;
  apply: string;
  discard: string;
  applied: string;
  discarded: string;
  conflict: string;
  failed: string;
  approve: string;
  reject: string;
  answer: string;
  otherAnswer: string;
  /** Caja libre al final de una pregunta (aprobar/rechazar o selección múltiple de una pregunta). */
  comment: string;
  /** Caja libre al final de un bloque de varias preguntas. */
  instructions: string;
  /** Botón de envío de un formulario por elementos (se le añade el progreso, ver `formSubmitProgress`). */
  formSubmit: string;
  /**
   * Texto del botón de envío de un formulario con su progreso: `{label}` es `formSubmit` (o el `submitLabel` de la pregunta),
   * `{n}` los elementos listos y `{m}` los pendientes de enviar. Por defecto «{label} ({n} of {m})».
   */
  formSubmitProgress: string;
  /** Rótulo por defecto de la caja de texto de un elemento con `allowText`. */
  formText: string;
  /** Marca de un elemento ya enviado en este formulario. */
  formSent: string;
  /** Aviso de un elemento cuya opción elegida exige texto. */
  formNeedsText: string;
  cancelled: string;
  retryable: string;
  tokensIn: string;
  tokensOut: string;
  added: string;
  changed: string;
  removed: string;
  /** Aviso de una propuesta cuya validación en el servidor no salió limpia (`validation.valid === false`). */
  validationNotClean: string;
  empty: string;
  retry: string;
  /** Encabezado del bloque de código que sustituye a un diagrama Mermaid inválido. */
  mermaidError: string;
  /** Nombre accesible del visor de diagramas y título de su pantalla completa. */
  mermaidDiagram: string;
  /** Nombre accesible de la barra de herramientas del visor. */
  mermaidToolbar: string;
  /** Hueco del diagrama mientras llega o se dibuja. */
  mermaidRendering: string;
  /** Botones de zoom del visor (aria-label y title). */
  mermaidZoomIn: string;
  mermaidZoomOut: string;
  /** Prefijo accesible del porcentaje («Zoom 85 %»). */
  mermaidZoomLevel: string;
  /** Ajustar el diagrama para verlo entero. */
  mermaidFit: string;
  /** Tamaño real. */
  mermaidActualSize: string;
  /** Abrir el diagrama a pantalla completa. */
  mermaidFullscreen: string;
  /** Selector de tema del diagrama. */
  mermaidTheme: string;
  /** Nombres de los temas del selector. */
  mermaidThemeAuto: string;
  mermaidThemeColorful: string;
  mermaidThemeColorfulSketch: string;
  mermaidPattern: string;
  codeBlock: string;
  mermaidPngOptions: string;
  mermaidPngTransparent: string;
  mermaidPngScale: string;
  mermaidPngDarkHint: string;
  codeCopy: string;
  codeExpand: string;
  /** Visor de diagramas Excalidraw (bloques ```excalidraw). */
  excalidrawDiagram: string;
  excalidrawLoading: string;
  excalidrawCopy: string;
  excalidrawDownload: string;
  excalidrawViewJson: string;
  excalidrawHideJson: string;
  excalidrawFullscreen: string;
  mermaidPatternNone: string;
  mermaidPatternDots: string;
  mermaidPatternGrid: string;
  mermaidThemeSketch: string;
  mermaidThemeClean: string;
  mermaidThemeDefault: string;
  mermaidThemeNeutral: string;
  mermaidThemeForest: string;
  mermaidThemeDark: string;
  mermaidThemeBase: string;
  /** Ver/ocultar el código fuente del diagrama. */
  mermaidShowSource: string;
  mermaidHideSource: string;
  /** Copiar el código fuente del diagrama. */
  mermaidCopySource: string;
  /** Descargas del diagrama. */
  mermaidDownloadSvg: string;
  mermaidDownloadPng: string;
  /** Ayuda de teclado del visor (aria-describedby y title). */
  mermaidKeyboardHelp: string;
  /** Búsqueda dentro del diagrama: botón, caja y navegación entre coincidencias. */
  mermaidSearch: string;
  mermaidSearchNext: string;
  mermaidSearchPrev: string;
  step: string;
  steps: string;
  stepsWithErrors: string;
  attachments: string;
  /** Botón de clip del cuadro de mensaje (`attachments` de ChatView): aria-label y title. */
  attach: string;
  /** Lista de adjuntos pendientes del cuadro de mensaje. */
  pendingAttachments: string;
  /** Prefijo del botón que quita un adjunto pendiente («Quitar informe.pdf»). */
  removeAttachment: string;
  agent: string;
  agents: string;
  /** Resumen del panel al terminar: «Completado · 3 acciones · 4,2 s» (sin ceros). */
  done: string;
  countAction: string;
  countActions: string;
  /** Nombre accesible (aria-label y title) del icono de cada tipo de nodo; sustituye a una etiqueta de clase visible. */
  iconStep: string;
  iconCall: string;
  /** Resumen del panel mientras corre: «En curso: <nodo>». */
  nowRunning: string;
  /** @deprecated Sin uso: las herramientas van intercaladas en la caja del paso, sin bloque plegable «Llamadas». */
  toolsToggle: string;
  /** «intento 2» junto al nombre de un agente reintentado. */
  attempt: string;
  /** Botón de solo icono que abre el inspector de la herramienta (`toolInspector`): aria-label y title. */
  toolInspect: string;
  /** Título del inspector de herramienta. */
  toolInspectorTitle: string;
  /** Inspector de la entrada del modelo en un paso `llm` (`step.input`): botón de icono, título y secciones. */
  stepInspect: string;
  stepInspectorTitle: string;
  stepInputModel: string;
  stepInputSystem: string;
  stepInputUser: string;
  stepInputTools: string;
  stepInputTruncated: string;
  /** Inspector: nombre técnico de la herramienta y textos de presentación de inicio y fin (`display`). */
  toolTechName: string;
  toolDisplayStart: string;
  toolDisplayEnd: string;
  toolInput: string;
  toolOutput: string;
  toolNoInput: string;
  toolNoOutput: string;
  /** Salida todavía no disponible (la herramienta sigue en curso). */
  toolOutputPending: string;
  toolOutputTruncated: string;
  /** La herramienta falló y no dejó mensaje. */
  toolFailed: string;
  /** Franja de actividad en curso (`ActivityStrip`, `activity` de ChatView): nombre accesible de la lista. */
  activity: string;
  /**
   * Resumen accesible de la franja: recuento de elementos (`{n}` se sustituye por el número). Genérico por defecto («3
   * running»); el anfitrión pone su nombre («3 agentes activos»).
   */
  activityCountOne: string;
  activityCountMany: string;
  /**
   * El recuento como función, para idiomas con más formas de plural que una y varias (p. ej. con `Intl.PluralRules`); si
   * está, gana a `activityCountOne`/`activityCountMany`.
   */
  activityCount?: (n: number) => string;
  /** Añadido al resumen cuando hay elementos en `attention` (`{n}` se sustituye por el número). */
  activityAttentionOne: string;
  activityAttentionMany: string;
  /** Como `activityCount`, para `activityAttentionOne`/`activityAttentionMany`. */
  activityAttentionCount?: (n: number) => string;
  /** Texto de cada estado de la franja (visible salvo `running`, que lo dicen el punto y el cronómetro). */
  activityRunning: string;
  activityQueued: string;
  activityWaiting: string;
  activityAttention: string;
  /** Menú `/` del cuadro de mensaje (`slashEntries` de ChatView): nombre accesible de la lista. */
  slashMenu: string;
  /** Distintivo de una entrada del menú `/` que es un comando. */
  slashCommand: string;
  /** Distintivo de una entrada del menú `/` que es una skill. */
  slashSkill: string;
  /** Distintivo de una entrada del menú `/` que es un agente. */
  slashAgent: string;
  /** Cabeceras de las secciones del menú `/`: comandos, skills y agentes (cualquier otra clase usa su propio nombre). */
  slashSectionCommands: string;
  slashSectionSkills: string;
  slashSectionAgents: string;
  /** Subcabeceras de los agentes del menú `/` según su `group` (`catalog`, `library`, `conversation`). */
  slashGroupCatalog: string;
  slashGroupLibrary: string;
  slashGroupConversation: string;
  /** Texto de cualquier otro `group` que traigan las entradas del anfitrión; sin él se pinta el valor tal cual. */
  slashGroup?: (group: string) => string;
  /** Fila al final de una sección con más entradas que el tope (`{n}` se sustituye por las que quedan ocultas); al activarla se despliega. */
  slashMore: string;
  /** Fila al final de una sección desplegada: la vuelve a plegar. */
  slashLess: string;
  /** Texto del menú `/` cuando nada coincide con lo escrito (visible y anunciado). */
  slashNoMatch: string;
  /** Lo que anuncia la región viva del menú `/` al filtrar (`{n}` se sustituye por el número de entradas). */
  slashResultsOne: string;
  slashResultsMany: string;
  /** Como `activityCount`, para `slashResultsOne`/`slashResultsMany`. */
  slashResults?: (n: number) => string;
  /** Pie del menú `/`: cómo se usa con el teclado. */
  slashHint: string;
  copy: string;
  copied: string;
  close: string;
  jsonExpand: string;
  jsonCollapse: string;
  jsonKeys: string;
  jsonItems: string;
  /**
   * Textos que escribe el propio `ChatClient` (no la vista): se los pasa el anfitrión en `ChatClientOptions.labels` o con
   * `client.setLabels`. `clientBusy` es el mensaje del `Error` que lanza `send` con otro turno en vuelo; los demás van en el
   * evento `error` sintético que cierra un turno cortado: `clientConnectionLost` (código `connection.lost`) y, si el servidor
   * respondió con un estado HTTP de error (código `http.<estado>`), `clientHttpError` o, cuando trae cuerpo,
   * `clientHttpErrorBody` (`{status}` es el estado y `{body}` los primeros 300 caracteres del cuerpo).
   */
  clientBusy: string;
  clientConnectionLost: string;
  clientHttpError: string;
  clientHttpErrorBody: string;
  /**
   * @deprecated La interfaz ya no pinta clases («Agente», «Herramienta», «Paso»): cada nodo se titula con su `display`.
   * Estas claves se ignoran; se conservan solo para que un anfitrión que las pase siga compilando.
   */
  classAgent?: string;
  /** @deprecated Ver `classAgent`. */
  classStep?: string;
  /** @deprecated Ver `classAgent`. */
  classTool?: string;
  /** @deprecated Ver `classAgent`: el recuento por clase se sustituyó por `countAction(s)`. */
  countAgent?: string;
  /** @deprecated Ver `countAgent`. */
  countAgents?: string;
  /** @deprecated Ver `countAgent`. */
  countStep?: string;
  /** @deprecated Ver `countAgent`. */
  countSteps?: string;
  /** @deprecated Ver `countAgent`. */
  countTool?: string;
  /** @deprecated Ver `countAgent`. */
  countTools?: string;
}

/** English texts: the default of the view and of `ChatClient`. */
export const defaultLabels: Labels = {
  placeholder: "Type a message…",
  send: "Send",
  stop: "Stop",
  thinking: "Reasoning",
  toolRunning: "running…",
  apply: "Apply",
  discard: "Discard",
  applied: "Applied",
  discarded: "Discarded",
  conflict: "Conflict: the document changed; repeat the turn.",
  failed: "Could not apply it.",
  approve: "Approve",
  reject: "Reject",
  answer: "Answer",
  otherAnswer: "Another answer…",
  comment: "Additional comment (optional)",
  instructions: "Additional instructions (optional)",
  formSubmit: "Send answers",
  formSubmitProgress: "{label} ({n} of {m})",
  formText: "Text (optional)",
  formSent: "Sent",
  formNeedsText: "This option needs you to type the text.",
  cancelled: "Cancelled",
  retryable: "It can be retried.",
  tokensIn: "in",
  tokensOut: "out",
  added: "Added",
  changed: "Changed",
  removed: "Removed",
  validationNotClean: "The server's validation is not clean.",
  empty: "No messages yet.",
  retry: "Retry",
  mermaidError: "Invalid diagram",
  mermaidDiagram: "Diagram",
  mermaidToolbar: "Diagram tools",
  mermaidRendering: "Drawing diagram…",
  mermaidZoomIn: "Zoom in",
  mermaidZoomOut: "Zoom out",
  mermaidZoomLevel: "Zoom",
  mermaidFit: "Fit",
  mermaidActualSize: "Actual size (100 %)",
  mermaidFullscreen: "Expand",
  mermaidTheme: "Theme",
  mermaidThemeAuto: "Automatic",
  mermaidThemeColorful: "Colorful",
  mermaidThemeColorfulSketch: "Colorful + sketch",
  mermaidPattern: "Background",
  codeBlock: "Code",
  mermaidPngOptions: "PNG options",
  mermaidPngTransparent: "Transparent background",
  mermaidPngScale: "Scale",
  mermaidPngDarkHint: "In dark mode the text is light: it may be unreadable on a light background.",
  codeCopy: "Copy the code (as shown)",
  codeExpand: "Expand the code",
  excalidrawDiagram: "Diagram",
  excalidrawLoading: "Loading diagram…",
  excalidrawCopy: "Copy JSON",
  excalidrawDownload: "Download .excalidraw",
  excalidrawViewJson: "View JSON",
  excalidrawHideJson: "Hide JSON",
  excalidrawFullscreen: "Expand the diagram",
  mermaidPatternNone: "Plain",
  mermaidPatternDots: "Dots",
  mermaidPatternGrid: "Grid",
  mermaidThemeSketch: "Sketch (Excalidraw)",
  mermaidThemeClean: "Corporate",
  mermaidThemeDefault: "Classic",
  mermaidThemeNeutral: "Neutral",
  mermaidThemeForest: "Forest",
  mermaidThemeDark: "Dark",
  mermaidThemeBase: "Base",
  mermaidShowSource: "View source",
  mermaidHideSource: "Hide source",
  mermaidCopySource: "Copy source",
  mermaidDownloadSvg: "Download SVG",
  mermaidDownloadPng: "Download PNG",
  mermaidKeyboardHelp: "Drag or use the arrow keys to pan; Ctrl + wheel (in full screen, the wheel alone), pinch or +/− to zoom; 0 fits, 1 is 100 %; double-click fits.",
  mermaidSearch: "Search the diagram",
  mermaidSearchNext: "Next match",
  mermaidSearchPrev: "Previous match",
  step: "step",
  steps: "steps",
  stepsWithErrors: "with errors",
  attachments: "Message attachments",
  attach: "Attach files",
  pendingAttachments: "Pending attachments",
  removeAttachment: "Remove",
  agent: "agent",
  agents: "agents",
  attempt: "attempt",
  done: "Completed",
  countAction: "action",
  countActions: "actions",
  iconStep: "Step",
  iconCall: "Call",
  nowRunning: "Running",
  toolsToggle: "Calls",
  toolInspect: "View input and output",
  toolInspectorTitle: "Details",
  stepInspect: "View what is sent to the model",
  stepInspectorTitle: "Model input",
  stepInputModel: "Model",
  stepInputSystem: "System instructions",
  stepInputUser: "Message",
  stepInputTools: "Tools",
  stepInputTruncated: "Text truncated: the server only sends the first 16 KB of each part.",
  toolTechName: "Technical name",
  toolDisplayStart: "On start",
  toolDisplayEnd: "On end",
  toolInput: "Input",
  toolOutput: "Output",
  toolNoInput: "No input.",
  toolNoOutput: "No output.",
  toolOutputPending: "running…",
  toolOutputTruncated: "Output truncated: the server only sends the first 16384 characters.",
  toolFailed: "The tool failed.",
  activity: "Ongoing activity",
  activityCountOne: "1 running",
  activityCountMany: "{n} running",
  activityAttentionOne: "1 is waiting for your answer",
  activityAttentionMany: "{n} are waiting for your answer",
  activityRunning: "working",
  activityQueued: "queued",
  activityWaiting: "waiting",
  activityAttention: "waiting for your answer",
  slashMenu: "Commands, skills and agents",
  slashCommand: "command",
  slashSkill: "skill",
  slashAgent: "agent",
  slashSectionCommands: "Commands",
  slashSectionSkills: "Skills",
  slashSectionAgents: "Agents",
  slashGroupCatalog: "Catalog",
  slashGroupLibrary: "Library",
  slashGroupConversation: "This conversation",
  slashMore: "{n} more",
  slashLess: "Show less",
  slashNoMatch: "No match: Enter sends it as it is.",
  slashResultsOne: "1 result",
  slashResultsMany: "{n} results",
  slashHint: "↑↓ to move · Enter or Tab to pick · Esc to close",
  copy: "Copy",
  copied: "Copied",
  close: "Close",
  jsonExpand: "Expand",
  jsonCollapse: "Collapse",
  jsonKeys: "keys",
  jsonItems: "items",
  clientBusy: "A turn is already in progress.",
  clientConnectionLost: "The connection to the assistant was lost.",
  clientHttpError: "The server answered {status}",
  clientHttpErrorBody: "The server answered {status}: {body}",
};

/** Spanish texts, with the same keys as `defaultLabels` (typed `Labels`, so a missing key fails the typecheck). */
export const labelsEs: Labels = {
  placeholder: "Escribe un mensaje…",
  send: "Enviar",
  stop: "Detener",
  thinking: "Razonamiento",
  toolRunning: "en curso…",
  apply: "Aplicar",
  discard: "Descartar",
  applied: "Aplicada",
  discarded: "Descartada",
  conflict: "Conflicto: el documento cambió; repite el turno.",
  failed: "No se pudo aplicar.",
  approve: "Aprobar",
  reject: "Rechazar",
  answer: "Responder",
  otherAnswer: "Otra respuesta…",
  comment: "Comentario adicional (opcional)",
  instructions: "Instrucciones adicionales (opcional)",
  formSubmit: "Enviar respuestas",
  formSubmitProgress: "{label} ({n} de {m})",
  formText: "Texto (opcional)",
  formSent: "Enviado",
  formNeedsText: "Esta opción necesita que escribas el texto.",
  cancelled: "Cancelado",
  retryable: "Se puede reintentar.",
  tokensIn: "entrada",
  tokensOut: "salida",
  added: "Añadido",
  changed: "Cambiado",
  removed: "Quitado",
  validationNotClean: "La validación del servidor no es limpia.",
  empty: "Sin mensajes todavía.",
  retry: "Reintentar",
  mermaidError: "Diagrama no válido",
  mermaidDiagram: "Diagrama",
  mermaidToolbar: "Herramientas del diagrama",
  mermaidRendering: "Dibujando diagrama…",
  mermaidZoomIn: "Acercar",
  mermaidZoomOut: "Alejar",
  mermaidZoomLevel: "Zoom",
  mermaidFit: "Ajustar",
  mermaidActualSize: "Tamaño real (100 %)",
  mermaidFullscreen: "Ampliar",
  mermaidTheme: "Tema",
  mermaidThemeAuto: "Automático",
  mermaidThemeColorful: "Colorido",
  mermaidThemeColorfulSketch: "Colorido + boceto",
  mermaidPattern: "Fondo",
  codeBlock: "Código",
  mermaidPngOptions: "Opciones del PNG",
  mermaidPngTransparent: "Fondo transparente",
  mermaidPngScale: "Escala",
  mermaidPngDarkHint: "En modo oscuro el texto es claro: sobre un fondo claro puede no leerse.",
  codeCopy: "Copiar el código (tal como se ve)",
  codeExpand: "Ampliar el código",
  excalidrawDiagram: "Diagrama",
  excalidrawLoading: "Cargando diagrama…",
  excalidrawCopy: "Copiar JSON",
  excalidrawDownload: "Descargar .excalidraw",
  excalidrawViewJson: "Ver JSON",
  excalidrawHideJson: "Ocultar JSON",
  excalidrawFullscreen: "Ampliar el diagrama",
  mermaidPatternNone: "Liso",
  mermaidPatternDots: "Puntos",
  mermaidPatternGrid: "Cuadrícula",
  mermaidThemeSketch: "Boceto (Excalidraw)",
  mermaidThemeClean: "Corporativo",
  mermaidThemeDefault: "Clásico",
  mermaidThemeNeutral: "Neutro",
  mermaidThemeForest: "Bosque",
  mermaidThemeDark: "Oscuro",
  mermaidThemeBase: "Base",
  mermaidShowSource: "Ver código",
  mermaidHideSource: "Ocultar código",
  mermaidCopySource: "Copiar código",
  mermaidDownloadSvg: "Descargar SVG",
  mermaidDownloadPng: "Descargar PNG",
  mermaidKeyboardHelp: "Arrastra o usa las flechas para mover; Ctrl + rueda (a pantalla completa, la rueda sola), pellizco o +/− para el zoom; 0 ajusta, 1 es el 100 %; doble clic ajusta.",
  mermaidSearch: "Buscar en el diagrama",
  mermaidSearchNext: "Siguiente coincidencia",
  mermaidSearchPrev: "Coincidencia anterior",
  step: "paso",
  steps: "pasos",
  stepsWithErrors: "con error",
  attachments: "Adjuntos del mensaje",
  attach: "Adjuntar ficheros",
  pendingAttachments: "Adjuntos pendientes",
  removeAttachment: "Quitar",
  agent: "agente",
  agents: "agentes",
  attempt: "intento",
  done: "Completado",
  countAction: "acción",
  countActions: "acciones",
  iconStep: "Paso",
  iconCall: "Llamada",
  nowRunning: "En curso",
  toolsToggle: "Llamadas",
  toolInspect: "Ver entrada y salida",
  toolInspectorTitle: "Detalle",
  stepInspect: "Ver lo que se envía al modelo",
  stepInspectorTitle: "Entrada del modelo",
  stepInputModel: "Modelo",
  stepInputSystem: "Instrucciones del sistema",
  stepInputUser: "Mensaje",
  stepInputTools: "Herramientas",
  stepInputTruncated: "Texto recortado: el servidor solo envía los primeros 16 KB de cada parte.",
  toolTechName: "Nombre técnico",
  toolDisplayStart: "Al empezar",
  toolDisplayEnd: "Al terminar",
  toolInput: "Entrada",
  toolOutput: "Salida",
  toolNoInput: "Sin entrada.",
  toolNoOutput: "Sin salida.",
  toolOutputPending: "en curso…",
  toolOutputTruncated: "Salida recortada: el servidor solo envía los primeros 16384 caracteres.",
  toolFailed: "La herramienta falló.",
  activity: "Actividad en curso",
  activityCountOne: "1 en curso",
  activityCountMany: "{n} en curso",
  activityAttentionOne: "1 espera tu respuesta",
  activityAttentionMany: "{n} esperan tu respuesta",
  activityRunning: "trabajando",
  activityQueued: "en cola",
  activityWaiting: "esperando",
  activityAttention: "espera tu respuesta",
  slashMenu: "Comandos, skills y agentes",
  slashCommand: "comando",
  slashSkill: "skill",
  slashAgent: "agente",
  slashSectionCommands: "Comandos",
  slashSectionSkills: "Skills",
  slashSectionAgents: "Agentes",
  slashGroupCatalog: "Catálogo",
  slashGroupLibrary: "Biblioteca",
  slashGroupConversation: "Esta conversación",
  slashMore: "{n} más",
  slashLess: "Mostrar menos",
  slashNoMatch: "Nada coincide: Enter lo envía tal cual.",
  slashResultsOne: "1 resultado",
  slashResultsMany: "{n} resultados",
  slashHint: "↑↓ para moverte · Enter o Tab para elegir · Esc para cerrar",
  copy: "Copiar",
  copied: "Copiado",
  close: "Cerrar",
  jsonExpand: "Desplegar",
  jsonCollapse: "Plegar",
  jsonKeys: "claves",
  jsonItems: "elementos",
  clientBusy: "Ya hay un turno en curso.",
  clientConnectionLost: "Se perdió la conexión con el asistente.",
  clientHttpError: "El servidor respondió {status}",
  clientHttpErrorBody: "El servidor respondió {status}: {body}",
};

/** Sustituye los huecos `{nombre}` de un texto por sus valores; un hueco sin valor se deja tal cual. */
export function fmt(template: string, params: Readonly<Record<string, string | number>>): string {
  return template.replace(/\{(\w+)\}/g, (whole, name: string) => (Object.hasOwn(params, name) ? String(params[name]) : whole));
}
