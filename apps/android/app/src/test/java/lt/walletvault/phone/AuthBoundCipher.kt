package lt.walletvault.phone

import android.security.keystore.UserNotAuthenticatedException
import java.security.AlgorithmParameters
import java.security.Key
import java.security.Provider
import java.security.SecureRandom
import java.security.spec.AlgorithmParameterSpec
import javax.crypto.Cipher
import javax.crypto.CipherSpi
import javax.crypto.IllegalBlockSizeException

/** Test-only provider model: Android can cache an unauthenticated AAD update until doFinal.
 * Real bytes use the host AES-GCM provider. This is NOT a physical hardware implementation. */
internal class AuthBoundCipher private constructor(val guard: Guard) : Cipher(guard, provider, "AES/GCM/NoPadding") {
    constructor() : this(Guard())
    companion object { private val provider = object : Provider("WalletVaultTest", 1.0, "Test-only auth-bound cipher") {} }
    class Guard : CipherSpi() {
        private val delegate = Cipher.getInstance("AES/GCM/NoPadding")
        var approved = false
        var earlyAad = false
        var aadUpdates = 0
        var finishFailure: Exception? = null
        override fun engineSetMode(mode: String) { require(mode == "GCM") }
        override fun engineSetPadding(padding: String) { require(padding == "NoPadding") }
        override fun engineGetBlockSize() = delegate.blockSize
        override fun engineGetOutputSize(inputLen: Int) = delegate.getOutputSize(inputLen)
        override fun engineGetIV(): ByteArray? = delegate.iv
        override fun engineGetParameters(): AlgorithmParameters? = delegate.parameters
        override fun engineInit(mode: Int, key: Key, random: SecureRandom?) { delegate.init(mode, key, random) }
        override fun engineInit(mode: Int, key: Key, params: AlgorithmParameterSpec?, random: SecureRandom?) { delegate.init(mode, key, params, random) }
        override fun engineInit(mode: Int, key: Key, params: AlgorithmParameters?, random: SecureRandom?) { delegate.init(mode, key, params, random) }
        override fun engineUpdate(input: ByteArray, offset: Int, length: Int): ByteArray? = delegate.update(input, offset, length)
        override fun engineUpdate(input: ByteArray, offset: Int, length: Int, output: ByteArray, outputOffset: Int) = delegate.update(input, offset, length, output, outputOffset)
        override fun engineUpdateAAD(input: ByteArray, offset: Int, length: Int) {
            if (!approved) earlyAad = true // Mirror cached exception; updateAAD need not throw here.
            else { aadUpdates++; delegate.updateAAD(input, offset, length) }
        }
        override fun engineDoFinal(input: ByteArray, offset: Int, length: Int): ByteArray {
            if (earlyAad || !approved) throw IllegalBlockSizeException().apply { initCause(UserNotAuthenticatedException()) }
            finishFailure?.let { throw it }
            return delegate.doFinal(input, offset, length)
        }
        override fun engineDoFinal(input: ByteArray, offset: Int, length: Int, output: ByteArray, outputOffset: Int): Int {
            val bytes = engineDoFinal(input, offset, length); bytes.copyInto(output, outputOffset); return bytes.size
        }
    }
}
