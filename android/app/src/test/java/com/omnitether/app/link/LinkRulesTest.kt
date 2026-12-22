package com.omnitether.app.link

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class LinkRulesTest {
    @Test fun plaintextIsNotTrustedAfterKeys() {
        for (t in listOf("welcome", "pending", "set", "pong", "bye", "avail", "challenge")) {
            assertFalse(t, LinkProto.accepts(t, keyed = true, sealed = false))
            assertTrue(t, LinkProto.accepts(t, keyed = true, sealed = true))
        }
        assertTrue(LinkProto.accepts("error", keyed = true, sealed = false))
        assertTrue(LinkProto.accepts("challenge", keyed = false, sealed = false))
        assertFalse(LinkProto.accepts("welcome", keyed = false, sealed = false))
    }

    @Test fun subnets() {
        assertTrue(LocalRoute.sameSubnet("192.168.1.7", "192.168.1.200", 24))
        assertFalse(LocalRoute.sameSubnet("192.168.1.7", "192.168.2.7", 24))
        assertTrue(LocalRoute.sameSubnet("10.1.2.3", "10.1.250.1", 16))
        assertFalse(LocalRoute.sameSubnet("192.168.1.7", "127.0.0.1", 24))
        assertFalse(LocalRoute.sameSubnet("192.168.1.7", "pc.local", 24))
    }
}
