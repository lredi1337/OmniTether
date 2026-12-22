package com.mousetether.app.input

import android.content.Context
import android.os.Handler
import android.os.Looper
import android.text.Editable
import android.text.InputType
import android.text.Selection
import android.text.SpannableStringBuilder
import android.view.KeyCharacterMap
import android.view.KeyEvent
import android.view.View
import android.view.inputmethod.BaseInputConnection
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputConnection
import android.view.inputmethod.InputMethodManager
import android.view.inputmethod.TextAttribute
import androidx.annotation.RequiresApi

/** Куда уходит набранное. */
interface KeySink {
    /** Обычный текст (может содержать \n). */
    fun text(s: String)
    /** Удалить n символов слева. */
    fun backspace(n: Int)
    /** Отдельная клавиша (enter, tab, стрелки…). */
    fun key(name: String)
    /** Символ, набранный при активных Ctrl/Alt/Win: true — обработан как сочетание. */
    fun comboChar(c: Char): Boolean
    /** Клавиша с модификаторами с физической (Bluetooth/USB) клавиатуры телефона. */
    fun hardwareKey(name: String, mods: List<String>)
}

/**
 * Невидимое поле, которое принимает системную клавиатуру (Gboard, Samsung, SwiftKey…) со всеми её
 * возможностями: подсказки, свайп-набор, голосовой ввод, любая раскладка.
 *
 * Клавиатура правит свой внутренний текст (составление слова, автозамена), а мы после каждой правки
 * сравниваем его с тем, что уже ушло на ПК, и досылаем разницу: «стёрто N символов + новый хвост».
 */
class KeyboardCapture(context: Context) : View(context) {
    var sink: KeySink? = null
    private val handler = Handler(Looper.getMainLooper())
    private var editable: Editable = SpannableStringBuilder()
    private var sent = ""
    private var connection: Conn? = null

    init {
        isFocusable = true
        isFocusableInTouchMode = true
    }

    override fun onCheckIsTextEditor() = true

    override fun onCreateInputConnection(outAttrs: EditorInfo): InputConnection {
        outAttrs.inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_MULTI_LINE or InputType.TYPE_TEXT_FLAG_CAP_SENTENCES
        outAttrs.imeOptions = EditorInfo.IME_FLAG_NO_EXTRACT_UI or EditorInfo.IME_FLAG_NO_FULLSCREEN or EditorInfo.IME_ACTION_NONE
        outAttrs.initialSelStart = editable.length
        outAttrs.initialSelEnd = editable.length
        return Conn().also { connection = it }
    }

    private val imm get() = context.getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager

    fun show() {
        requestFocus()
        // сразу после requestFocus поле ещё не стало «текущим» для клавиатуры — показываем следующим кадром
        post { imm.showSoftInput(this, 0) }
    }

    fun hide() {
        forget()
        imm.hideSoftInputFromWindow(windowToken, 0)
    }

    /**
     * Курсор на ПК ушёл в другое место (клик, стрелки, Home…): то, что набрано раньше, больше не перед ним.
     * Без этого автозамена следующего слова стёрла бы чужие символы.
     */
    fun forget() = postReset()

    /** Забыть набранное. keepTail — оставить конец текста как контекст для подсказок (длинный буфер). */
    private fun reset(keepTail: Boolean = false) {
        val tail = if (keepTail) sent.takeLast(24).dropWhile { it.isLowSurrogate() }.let { t -> t.substring(t.indexOf(' ').let { if (it in 0 until t.length - 1) it + 1 else 0 }) } else ""
        editable.clear()
        editable.append(tail)
        Selection.setSelection(editable, editable.length)
        sent = tail
        connection?.let { imm.restartInput(this) }
    }

    private var resetPosted = false
    private fun postReset() {
        if (resetPosted) return
        resetPosted = true
        handler.post { resetPosted = false; reset() }
    }

    /** Пока клавиатура составляет слово, сбрасывать нельзя: она пришлёт его заново целиком (дубль). */
    private val composing get() = BaseInputConnection.getComposingSpanStart(editable) != -1

    /** Сравнить текст поля с отправленным и дослать разницу. */
    private fun sync() {
        val now = editable.toString()
        if (now == sent) return
        val s = sink ?: run { sent = now; return }
        val p = Graphemes.commonPrefix(now, sent)
        // Backspace на ПК стирает символ целиком, эмодзи из нескольких частей — тоже
        val removed = Graphemes.count(sent, p)
        val added = now.substring(p)
        // сочетание: один новый символ при активном модификаторе
        if (removed == 0 && added.length == 1 && s.comboChar(added[0])) {
            sent = now
            postReset()
            return
        }
        if (removed > 0) s.backspace(removed)
        if (added.isNotEmpty()) s.text(added)
        sent = now
        if (added.contains('\n')) postReset()
        else if (now.length > 200 && !composing && !resetPosted) handler.post { reset(keepTail = true) }
    }

    /** Стереть n символов перед тем, что есть в поле (этот текст набирали не здесь). Курсор ПК стоит в конце поля. */
    private fun eraseBefore(n: Int) {
        val tail = editable.toString()
        if (tail.isNotEmpty()) sink?.backspace(Graphemes.count(tail))
        sink?.backspace(n)
        if (tail.isNotEmpty()) sink?.text(tail)
    }

    private inner class Conn : BaseInputConnection(this@KeyboardCapture, true) {
        override fun getEditable(): Editable = this@KeyboardCapture.editable

        override fun commitText(text: CharSequence?, newCursorPosition: Int): Boolean {
            val r = super.commitText(text, newCursorPosition); sync(); return r
        }

        override fun setComposingText(text: CharSequence?, newCursorPosition: Int): Boolean {
            val r = super.setComposingText(text, newCursorPosition); sync(); return r
        }

        override fun finishComposingText(): Boolean {
            val r = super.finishComposingText(); sync(); return r
        }

        override fun setComposingRegion(start: Int, end: Int): Boolean {
            val r = super.setComposingRegion(start, end); sync(); return r
        }

        override fun deleteSurroundingText(beforeLength: Int, afterLength: Int): Boolean {
            // поле пустое (или стираем больше, чем знаем) — недостающее стираем прямо на ПК
            val cursor = Selection.getSelectionStart(editable).coerceAtLeast(0)
            val extra = (beforeLength - cursor).coerceIn(0, 500) // unknown text outside the local buffer
            val r = super.deleteSurroundingText(beforeLength, afterLength)
            sync()
            if (extra > 0) eraseBefore(extra)
            return r
        }

        override fun deleteSurroundingTextInCodePoints(beforeLength: Int, afterLength: Int): Boolean {
            val cursor = Selection.getSelectionStart(editable).coerceAtLeast(0)
            val extra = (beforeLength - Character.codePointCount(editable, 0, cursor)).coerceIn(0, 500)
            val r = super.deleteSurroundingTextInCodePoints(beforeLength, afterLength)
            sync()
            if (extra > 0) eraseBefore(extra)
            return r
        }

        @RequiresApi(34)
        override fun replaceText(start: Int, end: Int, text: CharSequence, newCursorPosition: Int, textAttribute: TextAttribute?): Boolean {
            val r = super.replaceText(start, end, text, newCursorPosition, textAttribute); sync(); return r
        }

        override fun sendKeyEvent(event: KeyEvent): Boolean {
            if (event.action != KeyEvent.ACTION_DOWN) return true
            when (event.keyCode) {
                KeyEvent.KEYCODE_DEL -> {
                    val a = Selection.getSelectionStart(editable).coerceAtLeast(0)
                    val b = Selection.getSelectionEnd(editable).coerceAtLeast(0)
                    when {
                        a != b -> { editable.delete(minOf(a, b), maxOf(a, b)); sync() }
                        a > 0 -> { editable.delete(Graphemes.floor(editable, a - 1), a); sync() }
                        else -> eraseBefore(1)
                    }
                }
                KeyEvent.KEYCODE_ENTER, KeyEvent.KEYCODE_NUMPAD_ENTER -> { sink?.key("enter"); postReset() }
                // курсор на ПК уходит от набранного — забываем его, иначе следующая правка попадёт не туда
                KeyEvent.KEYCODE_FORWARD_DEL -> away("delete")
                KeyEvent.KEYCODE_TAB -> away("tab")
                KeyEvent.KEYCODE_ESCAPE -> away("esc")
                KeyEvent.KEYCODE_DPAD_LEFT -> away("left")
                KeyEvent.KEYCODE_DPAD_RIGHT -> away("right")
                KeyEvent.KEYCODE_DPAD_UP -> away("up")
                KeyEvent.KEYCODE_DPAD_DOWN -> away("down")
                KeyEvent.KEYCODE_MOVE_HOME -> away("home")
                KeyEvent.KEYCODE_MOVE_END -> away("end")
                else -> {
                    val c = event.unicodeChar and KeyCharacterMap.COMBINING_ACCENT_MASK
                    if (c != 0) {
                        // цифры и знаки, которые клавиатура шлёт событиями, — в поле, чтобы следующая правка посчиталась верно
                        val cursor = Selection.getSelectionStart(editable).coerceAtLeast(0)
                        editable.insert(cursor, String(Character.toChars(c)))
                        sync()
                    }
                }
            }
            return true
        }

        private fun away(key: String) { sink?.key(key); postReset() }

        override fun performEditorAction(actionCode: Int): Boolean {
            sink?.key("enter"); postReset(); return true
        }
    }

    // ── физическая клавиатура, подключённая к телефону ──

    override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean {
        val s = sink ?: return super.onKeyDown(keyCode, event)
        val name = HW_KEYS[keyCode]
        val mods = buildList {
            if (event.isCtrlPressed) add("ctrl")
            if (event.isAltPressed) add("alt")
            if (event.isMetaPressed) add("win")
            if (event.isShiftPressed && (name != null || size > 0)) add("shift")
        }
        if (name != null) { s.hardwareKey(name, mods); forget(); return true }
        // у «мёртвых» клавиш (´ ^ ~) старший бит — признак ударения, а не часть символа
        val plain = event.getUnicodeChar(event.metaState and (KeyEvent.META_SHIFT_MASK or KeyEvent.META_CAPS_LOCK_ON)) and KeyCharacterMap.COMBINING_ACCENT_MASK
        if (plain == 0) return super.onKeyDown(keyCode, event)
        if (mods.any { it != "shift" }) {
            s.hardwareKey(String(Character.toChars((event.getUnicodeChar(0) and KeyCharacterMap.COMBINING_ACCENT_MASK).takeIf { it != 0 } ?: plain)).lowercase(), mods)
            forget()
        } else {
            s.text(String(Character.toChars(plain)))
        }
        return true
    }

    override fun onKeyUp(keyCode: Int, event: KeyEvent) = if (sink != null && (HW_KEYS.containsKey(keyCode) || event.unicodeChar != 0)) true else super.onKeyUp(keyCode, event)

    private companion object {
        val HW_KEYS = mapOf(
            KeyEvent.KEYCODE_DEL to "backspace", KeyEvent.KEYCODE_FORWARD_DEL to "delete",
            KeyEvent.KEYCODE_ENTER to "enter", KeyEvent.KEYCODE_NUMPAD_ENTER to "enter",
            KeyEvent.KEYCODE_TAB to "tab", KeyEvent.KEYCODE_ESCAPE to "esc",
            KeyEvent.KEYCODE_DPAD_LEFT to "left", KeyEvent.KEYCODE_DPAD_RIGHT to "right",
            KeyEvent.KEYCODE_DPAD_UP to "up", KeyEvent.KEYCODE_DPAD_DOWN to "down",
            KeyEvent.KEYCODE_MOVE_HOME to "home", KeyEvent.KEYCODE_MOVE_END to "end",
            KeyEvent.KEYCODE_PAGE_UP to "pgup", KeyEvent.KEYCODE_PAGE_DOWN to "pgdn",
            KeyEvent.KEYCODE_INSERT to "insert", KeyEvent.KEYCODE_SYSRQ to "printscreen",
            KeyEvent.KEYCODE_F1 to "f1", KeyEvent.KEYCODE_F2 to "f2", KeyEvent.KEYCODE_F3 to "f3", KeyEvent.KEYCODE_F4 to "f4",
            KeyEvent.KEYCODE_F5 to "f5", KeyEvent.KEYCODE_F6 to "f6", KeyEvent.KEYCODE_F7 to "f7", KeyEvent.KEYCODE_F8 to "f8",
            KeyEvent.KEYCODE_F9 to "f9", KeyEvent.KEYCODE_F10 to "f10", KeyEvent.KEYCODE_F11 to "f11", KeyEvent.KEYCODE_F12 to "f12",
        )
    }
}
