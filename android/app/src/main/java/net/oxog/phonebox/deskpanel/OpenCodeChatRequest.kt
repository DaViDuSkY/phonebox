package net.oxog.phonebox.deskpanel

import org.json.JSONObject

/** Validation and result delivery for the OpenCode chat bridge, mirroring [HaVoiceRequest]. */
object OpenCodeChatRequest {
    /** Largest request id the panel may use; ids above it are rejected. */
    const val MAX_REQUEST_ID = 1_000_000_000

    /** The JSON body of a ~16 KB prompt, with room for the id. */
    const val MAX_BODY = 20_000

    /** True when the request stays inside every limit: id range, the agent's chat path, body size and timeout. */
    fun accepted(requestId: Int, pathAndQuery: String, body: String, timeout: Int): Boolean =
        requestId in 1..MAX_REQUEST_ID &&
            pathAndQuery == "/api/opencode/chat" &&
            body.length <= MAX_BODY &&
            timeout in 5000..30_000 // the prompt POST is short; the agent answers as soon as it holds the text

    /** Script calling window.onOpencodeChatResult with the reply status and the single JSON body ({ok} or {error}). */
    fun resultScript(requestId: Int, status: Int, body: String): String =
        "window.onOpencodeChatResult && window.onOpencodeChatResult(" +
            JSONObject()
                .put("requestId", requestId)
                .put("status", status)
                .put("body", body)
                .toString() +
            ")"
}
