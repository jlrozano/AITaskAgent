// Textos de la interfaz. Por defecto en español; el anfitrión puede pasar `labels` parciales.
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
  /** Botón de envío de un formulario por elementos (se le añade «(n de m)»). */
  formSubmit: string;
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
  copy: string;
  copied: string;
  close: string;
  jsonExpand: string;
  jsonCollapse: string;
  jsonKeys: string;
  jsonItems: string;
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

export const defaultLabels: Labels = {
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
  copy: "Copiar",
  copied: "Copiado",
  close: "Cerrar",
  jsonExpand: "Desplegar",
  jsonCollapse: "Plegar",
  jsonKeys: "claves",
  jsonItems: "elementos",
};
