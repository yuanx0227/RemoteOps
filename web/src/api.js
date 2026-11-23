import { reactive } from 'vue'

/** 当前登录的运维人员。loaded 表示是否已经向服务端确认过登录状态。 */
export const session = reactive({ user: null, loaded: false })

async function request(method, url, body) {
  const res = await fetch(url, {
    method,
    credentials: 'same-origin',
    headers: body !== undefined ? { 'Content-Type': 'application/json' } : {},
    body: body !== undefined ? JSON.stringify(body) : undefined,
  })
  const text = await res.text()
  let data = null
  try {
    data = text ? JSON.parse(text) : null
  } catch {
    data = null
  }
  if (res.status === 401 && !url.startsWith('/api/auth/')) {
    session.user = null
    window.location.href = '/login'
  }
  if (!res.ok) {
    throw new Error(data?.message || `请求失败（HTTP ${res.status}）`)
  }
  return data
}

export const api = {
  get: (url) => request('GET', url),
  post: (url, body) => request('POST', url, body ?? {}),
  put: (url, body) => request('PUT', url, body ?? {}),
  del: (url) => request('DELETE', url),
}

export async function loadSession() {
  try {
    session.user = await api.get('/api/auth/me')
  } catch {
    session.user = null
  }
  session.loaded = true
}

export function formatTime(iso) {
  if (!iso) return ''
  return new Date(iso).toLocaleString('zh-CN', { hour12: false })
}

export function formatSeconds(s) {
  s = Math.round(s || 0)
  if (s < 60) return `${s} 秒`
  return `${Math.floor(s / 60)} 分 ${s % 60} 秒`
}

export const ratingText = { correct: '答对', partial: '部分对', wrong: '答错' }
export const ratingType = { correct: 'success', partial: 'warning', wrong: 'danger' }
