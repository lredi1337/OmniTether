package com.mousetether.app.input

/**
 * Что Backspace стирает за одно нажатие: эмодзи целиком — с оттенком кожи, семьёй через соединитель, флагом из двух букв.
 * Ударение и другие надстрочные знаки программы стирают отдельно от буквы, поэтому здесь они тоже отдельные.
 */
internal object Graphemes {
    private const val ZWJ = 0x200D
    private fun extends(c: Int) = c == ZWJ || c in 0xFE00..0xFE0F || c == 0x20E3 || c in 0x1F3FB..0x1F3FF || c in 0xE0020..0xE007F
    private fun flag(c: Int) = c in 0x1F1E6..0x1F1FF

    private fun starts(s: CharSequence): List<Int> {
        val out = ArrayList<Int>(s.length)
        var joined = false
        var flags = 0
        var i = 0
        while (i < s.length) {
            val c = Character.codePointAt(s, i)
            if (i == 0 || !(extends(c) || joined || (flag(c) && flags % 2 == 1))) out.add(i)
            flags = if (flag(c)) flags + 1 else 0
            joined = c == ZWJ
            i += Character.charCount(c)
        }
        return out
    }

    /** Сколько нажатий сотрут s от from до конца. */
    fun count(s: CharSequence, from: Int = 0) = starts(s).count { it >= from }

    /** Начало символа, в который попадает p; граница (и конец строки) остаётся на месте. */
    fun floor(s: CharSequence, p: Int): Int = if (p >= s.length) s.length else starts(s).lastOrNull { it <= p } ?: 0

    /** Сколько символов слева совпадает у обеих строк, не разрезая ни одного эмодзи. */
    fun commonPrefix(a: String, b: String): Int {
        var p = 0
        val max = minOf(a.length, b.length)
        while (p < max && a[p] == b[p]) p++
        while (true) {
            val q = minOf(floor(a, p), floor(b, p))
            if (q == p) return p
            p = q
        }
    }
}
