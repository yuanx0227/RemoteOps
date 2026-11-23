<template>
  <div class="theme-switch" role="radiogroup" aria-label="主题">
    <button v-for="t in themes" :key="t.value" type="button" role="radio" class="option"
      :class="{ on: themeMode === t.value }" :aria-checked="themeMode === t.value" :aria-label="t.label" :title="t.label"
      @click.stop="setTheme(t.value)">
      <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8"
        stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
        <template v-if="t.value === 'system'">
          <rect x="3" y="4" width="18" height="12" rx="2" /><path d="M8 20h8M12 16v4" />
        </template>
        <template v-else-if="t.value === 'light'">
          <circle cx="12" cy="12" r="4" />
          <path d="M12 2.5v2M12 19.5v2M4.6 4.6l1.4 1.4M18 18l1.4 1.4M2.5 12h2M19.5 12h2M4.6 19.4L6 18M18 6l1.4-1.4" />
        </template>
        <template v-else>
          <path d="M20 14.5A8 8 0 0 1 9.5 4a8 8 0 1 0 10.5 10.5z" />
        </template>
      </svg>
    </button>
  </div>
</template>

<script setup>
import { setTheme, themeMode } from '../theme'

const themes = [
  { value: 'system', label: '跟随系统' },
  { value: 'light', label: '浅色' },
  { value: 'dark', label: '深色' },
]
</script>

<style scoped>
.theme-switch {
  display: inline-flex;
  gap: 2px;
}
.option {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 30px;
  height: 30px;
  padding: 0;
  border: none;
  border-radius: 8px;
  background: transparent;
  color: var(--text-muted);
  cursor: pointer;
}
.option:hover {
  color: var(--text);
}
.option.on {
  background: var(--active);
  color: var(--text);
}
</style>
