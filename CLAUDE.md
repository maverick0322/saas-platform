# CLAUDE.md — saas-platform

@AGENTS.md

## Instrucciones particulares de Claude Code

Claude Code actúa como agente alternativo para `saas-platform`. `AGENTS.md` (importado arriba) es la fuente canónica de reglas comunes del repositorio.

- Antes de editar, inspeccionar rama, `HEAD`, diff y estado local; conservar cambios ajenos y limitar las herramientas al repositorio y al encargo autorizado.
- Para cambios de varias partes, presentar un plan breve y mantener trazabilidad; no ampliar el diseño por iniciativa propia ni delegar tareas a otros agentes para eludir los límites del encargo.
- Solicitar permiso solo para acciones que lo requieran; no evadir sandbox, restricciones de red o aprobación de comandos. Nunca imprimir secretos en la conversación, salidas de terminal o reporte.
- Ejecutar y acreditar las verificaciones locales aplicables según `AGENTS.md`; distinguir pruebas simuladas, reales, CI y despliegue, entregando SHA/estado, diff resumido, resultados y condiciones pendientes.
- No hacer `commit`, `push`, `PR`, `merge`, promoción, publicación ni despliegue salvo autorización explícita del encargo para esa acción.
