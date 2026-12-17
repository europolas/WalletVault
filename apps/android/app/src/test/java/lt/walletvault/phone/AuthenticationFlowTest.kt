package lt.walletvault.phone

import org.junit.Assert.*
import org.junit.Test
import javax.crypto.Cipher

/** Deterministic lifecycle/callback tests; does not simulate hardware authentication. */
class AuthenticationFlowTest {
    private class Driver {
        var ready = true
        val queue = ArrayDeque<() -> Unit>()
        val timers = ArrayDeque<() -> Unit>()
        data class Call(val cipher: Cipher, val success: (Cipher) -> Unit, val error: (String) -> Unit)
        val calls = mutableListOf<Call>()
        val errors = mutableListOf<String>()
        val busy = mutableListOf<Boolean>()
        var cancellations = 0
        var launchFailure = false
        val flow = AuthenticationFlow(
            post = { queue.add(it) }, after = { delay, task -> assertEquals(5000L, delay); timers.add(task) },
            ready = { ready }, launch = { cipher, _, success, error ->
                if (launchFailure) throw IllegalStateException("driver failed")
                calls.add(Call(cipher, success, error)); { cancellations++; Unit }
            }, busyChanged = { busy.add(it) }, error = { errors.add(it) }
        )
        fun pump() { var limit = 20; while (queue.isNotEmpty()) { check(limit-- > 0); queue.removeFirst()() } }
        fun begin(done: (Cipher) -> Unit = {}): Cipher = Cipher.getInstance("AES/GCM/NoPadding").also { flow.authenticate(it, "test", done); pump() }
        fun approve(index: Int = calls.lastIndex) { calls[index].success(calls[index].cipher) }
        fun returnToApp() { ready = true; flow.wake(); pump() }
    }
    @Test fun promptWaitsForResumedFocusedHost() {
        val d = Driver(); d.ready = false; d.begin(); assertTrue(d.calls.isEmpty()); assertTrue(d.flow.isBusy)
        d.returnToApp(); assertEquals(1, d.calls.size)
    }
    @Test fun successNeverRunsContinuationInsideNativeCallback() {
        val d = Driver(); var done = false; d.begin { done = true }
        d.approve(); assertFalse(done); assertTrue(d.flow.isBusy)
        d.pump(); assertTrue(done); assertFalse(d.flow.isBusy); assertEquals(listOf(true, false), d.busy)
    }
    @Test fun successfulCallbackWhilePausedWaitsForResumeAndFocus() {
        val d = Driver(); var done = false; d.begin { done = true }; d.ready = false; d.flow.leftForeground()
        d.approve(); d.pump(); assertFalse(done); assertTrue(d.flow.isBusy)
        d.returnToApp(); assertTrue(done); assertTrue(d.errors.isEmpty())
    }
    @Test fun continuationCanStartNextOperationOnlyAfterFirstCallbackHasReturned() {
        val d = Driver(); d.begin { d.flow.authenticate(Cipher.getInstance("AES/GCM/NoPadding"), "second") {} }
        d.approve(); assertEquals(1, d.calls.size)
        d.pump(); assertEquals(2, d.calls.size); assertTrue(d.flow.isBusy)
        d.calls[0].error("late failure"); d.approve(0); d.pump()
        assertTrue(d.errors.isEmpty()); assertTrue(d.flow.isBusy)
        d.approve(1); d.pump(); assertFalse(d.flow.isBusy)
    }
    @Test fun duplicatedSuccessAndLateErrorProduceExactlyOneContinuation() {
        val d = Driver(); var count = 0; d.begin { count++ }; d.approve(); d.approve(); d.calls[0].error("late")
        d.pump(); d.approve(); d.pump(); assertEquals(1, count); assertTrue(d.errors.isEmpty())
    }
    @Test fun cancellationDiscardsEvenAlreadyQueuedSuccess() {
        val d = Driver(); var done = false; d.begin { done = true }; d.approve(); d.flow.close(); d.pump()
        assertFalse(done); assertEquals(1, d.cancellations); assertFalse(d.flow.isBusy)
        d.calls[0].error("cancelled"); assertTrue(d.errors.isEmpty())
    }
    @Test fun mismatchedCipherFailsClosed() {
        val d = Driver(); var done = false; d.begin { done = true }
        d.calls[0].success(Cipher.getInstance("AES/GCM/NoPadding")); d.pump()
        assertFalse(done); assertEquals(1, d.errors.size); assertFalse(d.flow.isBusy)
    }
    @Test fun missingSystemResultAfterReturningToAppReportsErrorInsteadOfHanging() {
        val d = Driver(); d.begin(); d.ready = false; d.flow.leftForeground(); d.returnToApp()
        assertEquals(1, d.timers.size); d.timers.removeFirst()()
        assertFalse(d.flow.isBusy); assertEquals(1, d.errors.size); assertEquals(1, d.cancellations)
    }
    @Test fun returnWatchdogDoesNotCancelCredentialScreenStillInForeground() {
        val d = Driver(); d.begin(); d.flow.leftForeground(); d.returnToApp()
        d.ready = false; d.timers.removeFirst()(); assertTrue(d.flow.isBusy); assertTrue(d.errors.isEmpty())
        d.approve(); d.pump(); assertTrue(d.flow.isBusy); d.returnToApp(); assertFalse(d.flow.isBusy)
    }
    @Test fun driverFailureReleasesBusyAndAllowsRetry() {
        val d = Driver(); d.launchFailure = true; d.begin(); assertFalse(d.flow.isBusy); assertEquals(listOf("driver failed"), d.errors)
        d.launchFailure = false; d.begin(); assertTrue(d.flow.isBusy); assertEquals(1, d.calls.size)
    }
    @Test fun parallelPromptIsRejectedWithoutReplacingCurrentRequest() {
        val d = Driver(); var done = false; d.begin { done = true }
        try { d.begin(); fail("parallel authentication accepted") } catch (_: IllegalStateException) { }
        assertEquals(1, d.calls.size); d.approve(); d.pump(); assertTrue(done)
    }
}
