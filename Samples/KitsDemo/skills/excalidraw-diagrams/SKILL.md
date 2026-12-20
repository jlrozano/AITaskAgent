---
name: excalidraw-diagrams
description: Devuelve un diagrama como escena de Excalidraw (bloque ```excalidraw que el chat dibuja y deja descargar como .excalidraw). Úsala cuando te pidan un dibujo, un esquema de cajas y flechas o un diagrama editable.
user-invocable: true
argument-hint: <qué quieres dibujar>
---

# Diagramas Excalidraw

Responde con **una frase** que diga qué has dibujado y, debajo, **un único bloque de código `excalidraw`** con la
escena completa. Nada de texto después del bloque. El chat lo muestra como diagrama (con copiar, descargar
`.excalidraw`, ver JSON y pantalla completa); el usuario puede abrir el fichero descargado en excalidraw.com
(menú → Abrir).

## El bloque

El nombre del fichero va en la línea de apertura del bloque, tras el lenguaje: `title=nombre.excalidraw` (sin espacios,
en minúsculas y con guiones; entre comillas si lleva espacios). Es lo que se usa al descargar.

````
```excalidraw title=flujo-de-alta.excalidraw
{ "type": "excalidraw", "version": 2, ... }
```
````

No uses ` ```json ` para la escena: el chat solo la reconoce como diagrama si el bloque es `excalidraw` (o un `json`
que sea una escena completa, pero no dependas de eso).

## Dentro de un documento

Cuando el diagrama va dentro de un texto más largo (un informe, una nota), no hace falta que sea lo único de la
respuesta: ponlo donde ayude al lector, cada escena en su propio bloque `excalidraw` con su `title=`. El resto del
documento sigue después del bloque con normalidad. Un diagrama por idea; si el documento necesita varios, cada uno con
su nombre.

## La escena

```json
{
  "type": "excalidraw",
  "version": 2,
  "source": "kitsdemo",
  "elements": [],
  "appState": { "viewBackgroundColor": "#ffffff", "gridSize": 20 },
  "files": {}
}
```

## Los elementos

Cada elemento lleva `id` (único, corto: `box-1`, `arrow-1`), `type`, `x`, `y`, `width`, `height`, `angle: 0`,
`strokeColor`, `backgroundColor`, `fillStyle: "solid"`, `strokeWidth: 2`, `roughness: 1`, `opacity: 100`,
`seed` (un entero cualquiera, distinto en cada elemento), `version: 1`, `isDeleted: false` y `boundElements`
(`null` o la lista de lo que tiene unido).

- **Cajas**: `rectangle` para pasos, `ellipse` para inicio y fin, `diamond` para decisiones. 180 × 80 como tamaño
  base; `roundness: { "type": 3 }` en los rectángulos.
- **Texto dentro de una caja**: un elemento `text` con `containerId` = id de la caja, `text` y `originalText` iguales,
  `fontSize: 20`, `fontFamily: 1`, `textAlign: "center"`, `verticalAlign: "middle"`. La caja lo lista en
  `boundElements` como `{ "id": "<id del texto>", "type": "text" }`.
- **Flechas**: `arrow` con `points` relativos a su `x`, `y` (`[[0, 0], [dx, dy]]`), `startBinding` y `endBinding`
  (`{ "elementId": "<caja>", "focus": 0, "gap": 8 }`) y `endArrowhead: "arrow"`. Las dos cajas la listan en sus
  `boundElements` como `{ "id": "<id de la flecha>", "type": "arrow" }`.

## Composición

- Un flujo va de izquierda a derecha, con 80 px entre cajas; si pasa de cinco pasos, en dos filas.
- Como mucho doce cajas: si el tema da para más, agrupa y dilo en la frase de arriba.
- Colores suaves de relleno con trazo oscuro: `#a5d8ff` (procesos), `#b2f2bb` (inicio y fin), `#ffec99`
  (decisiones), `#ffc9c9` (errores); trazo `#1e1e1e`.
- Etiquetas de dos a cuatro palabras, en el idioma del usuario.

Comprueba antes de responder que cada `containerId`, `elementId` y `boundElements` apunta a un id que existe y que el
JSON es válido (sin comentarios ni comas finales).
