import { ref } from 'vue'

/** 主题：light / dark / system。存在浏览器本地，每个人自己选；system 跟随操作系统。 */
const KEY = 'remoteops-theme'
const media = window.matchMedia('(prefers-color-scheme: dark)')

function read() {
  try {
    const v = localStorage.getItem(KEY)
    return v === 'light' || v === 'dark' ? v : 'system'
  } catch {
    return 'system'
  }
}

export const themeMode = ref(read())

function apply() {
  const dark = themeMode.value === 'dark' || (themeMode.value === 'system' && media.matches)
  // Element Plus 的深色变量挂在 html.dark 上，自己的颜色变量也跟着它切换。
  document.documentElement.classList.toggle('dark', dark)
  document.documentElement.style.colorScheme = dark ? 'dark' : 'light'
}

export function setTheme(mode) {
  themeMode.value = mode
  try {
    if (mode === 'system') localStorage.removeItem(KEY)
    else localStorage.setItem(KEY, mode)
  } catch {
    // 隐私模式等情况下存不了，只在本次生效。
  }
  apply()
}

media.addEventListener('change', apply)
apply()
