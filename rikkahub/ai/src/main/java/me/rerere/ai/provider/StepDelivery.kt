package me.rerere.ai.provider

import kotlinx.coroutines.CompletableDeferred

/**
 * Opt-in, per generation step. The provider registers its final receipt only after draining the
 * stream. The consumer commits it after writing the corresponding message. Never serialized.
 */
class StepDelivery {
    private val saved = CompletableDeferred<Unit>()
    private var acknowledge: (() -> Unit)? = null

    val pending: Boolean get() = acknowledge != null

    fun defer(receipt: () -> Unit) {
        check(!saved.isCompleted && acknowledge == null)
        acknowledge = receipt
    }

    suspend fun awaitSaved() = saved.await()

    fun commit() {
        val receipt = acknowledge ?: return
        acknowledge = null
        receipt()
        saved.complete(Unit)
    }
}
