package lt.walletvault.phone

import org.junit.Assert.assertEquals
import org.junit.Test

class NetworkLabelTest {
    @Test fun verifyAllUsesWindowsNetworkNames() {
        val ids = listOf("bitcoin", "ethereum", "solana", "tron", "base", "arbitrum", "monero")
        val labels = listOf("Bitcoin", "Ethereum", "Solana", "Tron", "Base", "Arbitrum", "Monero")
        assertEquals(labels, ids.map(::networkLabel))
    }
}
