package local.strata

import org.junit.Assert.*
import org.junit.Test

class VivoAttachmentsTest {
    @Test fun qualifiedProviderNeedsGrant() {
        val pkg = "local.strata.rikkahub.privacy.debug"
        assertFalse(validGrantAuthority("666@media", pkg, false))
        assertTrue(validGrantAuthority("666@media", pkg, true))
        assertFalse(validGrantAuthority("666@$pkg.fileprovider", pkg, true))
        assertFalse(validGrantAuthority("666@0@media", pkg, true))
        assertFalse(validGrantAuthority("other@media", pkg, true))
        assertFalse(validGrantAuthority("666@", pkg, true))
    }

    @Test fun providerScope() {
        val pkg = "example.chat"
        assertTrue(allowedAuthority("com.android.filemanager.provider", pkg))
        assertFalse(allowedAuthority(null, pkg))
        assertFalse(allowedAuthority("0@media", pkg))
        assertFalse(allowedAuthority("example.chat.fileprovider", pkg))
        assertFalse(allowedAuthority("example.chat.documents", pkg))
    }

    @Test fun fileManagerTypes() {
        assertEquals("text/plain", attachmentMime("Text/Plain; charset=UTF-8", "image/jpeg"))
        assertEquals("image/jpeg", attachmentMime("*/*", "image/jpeg"))
        assertEquals("application/pdf", attachmentMime("application/octet-stream", "application/pdf"))
        assertEquals("application/octet-stream", attachmentMime(null, null))
    }
}
