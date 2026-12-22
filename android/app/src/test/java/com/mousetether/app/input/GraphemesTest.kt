package com.mousetether.app.input

import org.junit.Assert.assertEquals
import org.junit.Test

class GraphemesTest {
    private val family = "👨\u200D👩\u200D👧"

    @Test fun oneBackspacePerEmoji() {
        assertEquals(6, Graphemes.count("привет"))
        for (e in listOf("😀", "👍🏽", family, "🇺🇦", "❤\uFE0F", "1\uFE0F\u20E3")) assertEquals(e, 1, Graphemes.count(e))
        assertEquals(2, Graphemes.count("🇺🇦🇵🇱"))
        assertEquals(2, Graphemes.count("е\u0301")) // ударение стирается отдельно
    }

    @Test fun prefixKeepsEmojiWhole() {
        assertEquals(2, Graphemes.commonPrefix("abc", "abd"))
        assertEquals(1, Graphemes.commonPrefix("a😀", "a😁")) // половина суррогатной пары совпадает
        assertEquals(1, Graphemes.commonPrefix("a👍🏽", "a👍"))
        assertEquals(0, Graphemes.commonPrefix("👨", family))
        assertEquals(3, Graphemes.commonPrefix("abc", "abc"))
    }

    @Test fun lastSymbol() {
        val s = "a$family"
        assertEquals(1, Graphemes.floor(s, s.length - 1))
        assertEquals(0, Graphemes.floor("ab", 0))
    }
}
