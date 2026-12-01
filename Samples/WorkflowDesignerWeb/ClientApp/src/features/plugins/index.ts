// Entrada pública de la feature para el resto de la aplicación: el botón «Añadir plugin…» (lo monta también Ajustes). La vista
// `PluginsView` NO se exporta aquí a propósito: `App` la carga con un import dinámico de su módulo y, exportada por este índice, que Ajustes
// importa de forma estática, dejaría de ir en su propio chunk.
export { AddPluginButton } from './AddPluginButton';
