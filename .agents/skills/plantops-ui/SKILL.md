---
name: plantops-ui
description: Edit or review Vue 3 and Element Plus UI in web/, enforcing repo conventions and screenshot verification.
---

# Plant Ops Frontend UI

Defer to this skill and [UI Component Conventions](../../../docs/CODE_STYLE.md#ui-组件约定) over generic UI skills when working in `web/`.

## Repo Conventions

- **Element Plus & i18n**: explicitly register newly used components in `web/src/main.ts`; wrap user-facing strings with `t()` (`locales/en.ts`), use `computed` for translated label lists, and use `messageRef` for delayed messages.
- **Panels & dirty state**: use `SidePanel` (`mode="dialog"` for simple edits; global `WorkOrderDrawer` for work orders from device/alarm context) and `useLeaveProtection` with reactive dirty/busy getters.
- **Styling & layout**: reuse `--el-*` design tokens and existing spacing (`4/8/16/24/32px`); keep `.el-*` internals intact; ensure no horizontal page overflow on narrow viewports (allow table-level horizontal scroll only) and keep drawer action bars from covering inputs.

## Visual Self-Check

For meaningful layout, styling, or responsive changes, verify visually before finishing: render the affected route in a browser, capture screenshots (including narrow viewport and open drawers/dialogs if changed), and open the actual PNG files to inspect for clipped text, wrapping, table scroll, and action-bar overlap.
