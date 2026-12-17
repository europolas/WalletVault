package lt.walletvault.phone

internal fun networkLabel(network: String): String = when (network) {
    "bitcoin" -> "Bitcoin"
    "ethereum" -> "Ethereum"
    "solana" -> "Solana"
    "tron" -> "Tron"
    "base" -> "Base"
    "arbitrum" -> "Arbitrum"
    "monero" -> "Monero"
    else -> network
}
