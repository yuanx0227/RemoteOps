/**
 * 让页面始终占满键盘上方的可见区域。
 *
 * 手机输入法弹出时，浏览器并不缩小页面的布局高度（iOS 完全不缩，Android Chrome 默认也只缩可见区域），
 * 100dvh 也不跟着变；浏览器只能把整页往上推来露出输入框，标题栏和最新的对话被顶出屏幕。
 * 这里用 visualViewport 拿到真正看得见的高度和被推上去的距离，写进 CSS 变量，#app 按它定位（见 style.css），
 * 键盘弹出时整个界面缩到键盘上方，对话区变矮，输入框贴着键盘。
 */
const vv = window.visualViewport

if (vv) {
  const root = document.documentElement
  let frame = 0

  const update = () => {
    frame = 0
    root.style.setProperty('--vv-height', `${Math.round(vv.height)}px`)
    root.style.setProperty('--vv-top', `${Math.round(vv.offsetTop)}px`)
  }
  // 键盘弹出的动画过程中会连续触发，合并到每帧一次。
  const schedule = () => {
    if (!frame) frame = requestAnimationFrame(update)
  }

  vv.addEventListener('resize', schedule)
  vv.addEventListener('scroll', schedule)
  update()
}
