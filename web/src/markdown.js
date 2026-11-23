import MarkdownIt from 'markdown-it'
import DOMPurify from 'dompurify'
import hljs from 'highlight.js/lib/core'
import bash from 'highlight.js/lib/languages/bash'
import csharp from 'highlight.js/lib/languages/csharp'
import ini from 'highlight.js/lib/languages/ini'
import java from 'highlight.js/lib/languages/java'
import javascript from 'highlight.js/lib/languages/javascript'
import json from 'highlight.js/lib/languages/json'
import powershell from 'highlight.js/lib/languages/powershell'
import python from 'highlight.js/lib/languages/python'
import sql from 'highlight.js/lib/languages/sql'
import xml from 'highlight.js/lib/languages/xml'
import yaml from 'highlight.js/lib/languages/yaml'

// 只注册现场排查常见的语言，控制体积。
for (const [name, lang] of Object.entries({ bash, csharp, ini, java, javascript, json, powershell, python, sql, xml, yaml })) {
  hljs.registerLanguage(name, lang)
}
hljs.registerAliases(['sh', 'shell'], { languageName: 'bash' })
hljs.registerAliases(['cs', 'c#'], { languageName: 'csharp' })
hljs.registerAliases(['ps', 'ps1'], { languageName: 'powershell' })
hljs.registerAliases(['toml', 'conf', 'properties'], { languageName: 'ini' })
hljs.registerAliases(['html', 'config'], { languageName: 'xml' })
hljs.registerAliases(['js'], { languageName: 'javascript' })
hljs.registerAliases(['yml'], { languageName: 'yaml' })

function escapeHtml(s) {
  return s.replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c])
}

/**
 * html: false —— 模型输出里的 HTML 一律按文本显示。
 * 模型的回答里会混进现场日志、配置、数据库里的内容，这些都可能被人刻意构造，不能当成 HTML 执行。
 * 渲染结果再经过 DOMPurify 过滤一遍，双重保险。
 */
const md = new MarkdownIt({ html: false, linkify: true, breaks: true, typographer: false })

md.renderer.rules.fence = (tokens, idx) => {
  const token = tokens[idx]
  const lang = (token.info || '').trim().split(/\s+/)[0].toLowerCase()
  const code = token.content.replace(/\n$/, '')
  const highlighted = lang && hljs.getLanguage(lang)
    ? hljs.highlight(code, { language: lang, ignoreIllegals: true }).value
    : escapeHtml(code)
  return (
    '<div class="md-code">' +
    `<div class="md-code-head"><span>${escapeHtml(lang || 'text')}</span>` +
    '<button type="button" class="md-copy" data-copy-code>复制</button></div>' +
    `<pre><code class="hljs">${highlighted}</code></pre></div>`
  )
}

// 链接一律在新窗口打开，且不把来源页带过去。
const defaultLinkOpen = md.renderer.rules.link_open || ((tokens, idx, options, env, self) => self.renderToken(tokens, idx, options))
md.renderer.rules.link_open = (tokens, idx, options, env, self) => {
  tokens[idx].attrSet('target', '_blank')
  tokens[idx].attrSet('rel', 'noopener noreferrer')
  return defaultLinkOpen(tokens, idx, options, env, self)
}

// 表格外面包一层，窄屏时可以横向滚动。
md.renderer.rules.table_open = () => '<div class="md-table"><table>'
md.renderer.rules.table_close = () => '</table></div>'

DOMPurify.addHook('afterSanitizeAttributes', (node) => {
  if (node.tagName === 'A') {
    node.setAttribute('target', '_blank')
    node.setAttribute('rel', 'noopener noreferrer')
  }
})

export function renderMarkdown(text) {
  return DOMPurify.sanitize(md.render(text || ''), {
    ADD_ATTR: ['target', 'data-copy-code'],
    FORBID_TAGS: ['style', 'img', 'iframe', 'form', 'input'],
  })
}

export async function copyText(text) {
  try {
    await navigator.clipboard.writeText(text)
  } catch {
    // 非 https 页面没有剪贴板 API，退回到旧办法。
    const ta = document.createElement('textarea')
    ta.value = text
    ta.style.position = 'fixed'
    ta.style.opacity = '0'
    document.body.appendChild(ta)
    ta.select()
    document.execCommand('copy')
    ta.remove()
  }
}
