package com.mousetether.app

import org.junit.Assert.*
import org.junit.Test

class InputRulesTest {
    @Test fun chunks() {
        for (n in listOf(0, 4095, 4096, 4097, 10000)) {
            val text = "я".repeat(n) + "😀".repeat(3000)
            val chunks = text.textChunks().toList()
            assertEquals(text, chunks.joinToString(""))
            assertTrue(chunks.all { it.length <= 4096 && !it.last().isHighSurrogate() })
        }
    }

    @Test fun lossAfterSuccess() {
        val d = DeliveryMonitor()
        assertFalse(d.lost(20, 20))
        assertFalse(d.lost(40, 20))
        assertFalse(d.lost(40, 20))
        assertTrue(d.lost(60, 20))
    }

    @Test fun delayedDelivery() {
        val d = DeliveryMonitor()
        assertFalse(d.lost(12, 0))
        assertFalse(d.lost(20, 12))
        assertFalse(d.lost(25, 12))
        assertTrue(d.lost(40, 12))
    }

    @Test fun scrollRates() {
        for (n in listOf(1, 20, 60, 90, 120)) {
            val g = ScrollGesture()
            var total = 0f
            repeat(n) { total += g.step(0f, 20f/n)?.second ?: 0f }
            assertEquals(10f, total, 0.001f)
        }
    }

    @Test fun hintFollowsTapSettings() {
        assertTrue(padHint(true, "right", "middle").contains("2 пальца — прокрутка · касание — правый клик"))
        assertTrue(padHint(true, "off", "left").contains("3 пальца — жесты · касание — левый клик"))
        assertFalse(padHint(true, "off", "off").contains("касание — правый"))
        assertFalse(padHint(false, "right", "middle").contains("касание"))
    }
}
