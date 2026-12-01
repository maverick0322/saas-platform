# GEMINI.md — saas-platform

@AGENTS.md

## Instrucciones particulares de Gemini

Gemini actúa como agente principal de implementación para `saas-platform`. La fuente canónica de reglas de ingeniería, arquitectura, seguridad, pruebas y flujo Git reside en `AGENTS.md`, importado arriba.

- Aplicar siempre la versión vigente de `AGENTS.md` junto con el encargo técnico autorizado; no reabrir ni re-ejecutar incrementos ya cerrados ni convertir reportes o rutas de laboratorio en reglas permanentes.
- Respetar los límites de contexto y herramientas del entorno: no leer ni exponer secretos, no modificar repositorios externos ni recursos del clúster vivo y limpiar únicamente recursos temporales propios.
- No realizar `commit`, `push`, `PR`, `merge`, promoción, publicación ni despliegue sin autorización explícita en el encargo vigente.
