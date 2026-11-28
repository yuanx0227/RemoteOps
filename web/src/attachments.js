/**
 * 运维附在消息里的图片和文件（docs/adr/0020）。
 * 图片发送前在浏览器里缩小，作为 data URL 随消息发出；文件选中后马上上传暂存，消息里只带暂存令牌，
 * agent 开始这一轮时云端再交给 DeepSeek 解析。
 */

/** 和服务端 CaseAttachmentStore 的上限一致。 */
export const MAX_IMAGES = 6
export const MAX_FILES = 5
export const MAX_FILE_MB = 30

/** 长边超过这个像素就缩小。DeepSeek 会把图缩到约 1300×1300，留些余量让截图里的小字还看得清。 */
const MAX_SIDE = 2048

/** 原图不超过这个大小、尺寸也不超时直接发原图（截图用 PNG 无损最清楚）。 */
const KEEP_ORIGINAL_BYTES = 1.5 * 1024 * 1024

const IMAGE_TYPES = ['image/png', 'image/jpeg', 'image/gif', 'image/webp']

/** 和服务端 CaseAttachmentStore.FileTypes 一致。 */
export const FILE_EXTS = ['pdf', 'doc', 'docx', 'ppt', 'pptx', 'xls', 'xlsx', 'csv', 'md', 'txt', 'json', 'log', 'xml', 'yaml', 'yml', 'ini', 'conf', 'config', 'sql']

export function acceptAttr({ images, files }) {
  return [...(images ? IMAGE_TYPES : []), ...(files ? FILE_EXTS.map((x) => '.' + x) : [])].join(',')
}

let seq = 0

/**
 * 一个待发送的附件。kind 是 image 或 file。value 发给服务端：图片是 data URL 或已有的图片编号，
 * 文件是暂存令牌或已有的文件编号；文件上传完之前 value 为空、uploading 为 true。src 是图片缩略图地址。
 */
export function imageAttachment(value, src = value) {
  return { key: `att-${++seq}`, kind: 'image', value, src }
}

export function fileAttachment({ value = '', name, size, uploading = false }) {
  return { key: `att-${++seq}`, kind: 'file', value, name, size, uploading }
}

/** 发消息时附件部分的请求体。 */
export function attachmentBody(list) {
  return {
    images: list.filter((a) => a.kind === 'image').map((a) => a.value),
    files: list.filter((a) => a.kind === 'file').map((a) => a.value),
  }
}

/** case 里已存的附件的地址（图片显示、文件下载）。 */
export function attachmentUrl(caseId, id) {
  return `/api/cases/${caseId}/attachments/${encodeURIComponent(id)}`
}

export function isImageFile(file) {
  return IMAGE_TYPES.includes(file.type)
}

export function isSupportedFile(file) {
  return FILE_EXTS.includes(fileExt(file.name))
}

export function fileExt(name) {
  const i = name.lastIndexOf('.')
  return i < 0 ? '' : name.slice(i + 1).toLowerCase()
}

export function formatSize(bytes) {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${Math.round(bytes / 1024)} KB`
  return `${(bytes / 1024 / 1024).toFixed(1)} MB`
}

/** 把选中、粘贴、拖进来的图片变成待发送的附件；不是支持的图片格式时抛错。 */
export async function imageFromFile(file) {
  if (!isImageFile(file)) throw new Error('只支持 PNG、JPEG、GIF、WebP 图片')
  const original = await readAsDataUrl(file)
  const img = await loadImage(original)
  const side = Math.max(img.naturalWidth, img.naturalHeight)
  if (side <= MAX_SIDE && file.size <= KEEP_ORIGINAL_BYTES) return imageAttachment(original)

  const scale = Math.min(1, MAX_SIDE / side)
  const canvas = document.createElement('canvas')
  canvas.width = Math.max(1, Math.round(img.naturalWidth * scale))
  canvas.height = Math.max(1, Math.round(img.naturalHeight * scale))
  const ctx = canvas.getContext('2d')
  // 转 JPEG 时透明部分会变黑，先铺白底。
  ctx.fillStyle = '#fff'
  ctx.fillRect(0, 0, canvas.width, canvas.height)
  ctx.drawImage(img, 0, 0, canvas.width, canvas.height)
  return imageAttachment(canvas.toDataURL('image/jpeg', 0.9))
}

/** 上传暂存一个文件，返回 { token, name, size }。 */
export async function uploadFile(file) {
  if (file.size > MAX_FILE_MB * 1024 * 1024) throw new Error(`「${file.name}」超过 ${MAX_FILE_MB} MB`)
  const form = new FormData()
  form.append('file', file, file.name)
  const res = await fetch('/api/uploads', { method: 'POST', body: form, credentials: 'same-origin' })
  let data = null
  try {
    data = await res.json()
  } catch {
    data = null
  }
  if (!res.ok) throw new Error(data?.message || `「${file.name}」上传失败（HTTP ${res.status}）`)
  return data
}

function readAsDataUrl(file) {
  return new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onload = () => resolve(reader.result)
    reader.onerror = () => reject(new Error('读取图片失败'))
    reader.readAsDataURL(file)
  })
}

function loadImage(src) {
  return new Promise((resolve, reject) => {
    const img = new Image()
    img.onload = () => resolve(img)
    img.onerror = () => reject(new Error('图片无法打开，可能已损坏'))
    img.src = src
  })
}
