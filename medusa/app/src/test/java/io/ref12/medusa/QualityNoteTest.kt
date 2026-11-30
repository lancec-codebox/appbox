package io.ref12.medusa

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/** 1.10.1: the job says when the file is a whole quality step below the one asked for; the short side counts. */
class QualityNoteTest {
    @Test fun a360pFileAskedAs720pIsReported() {
        assertEquals("Downloaded 360p: YouTube offered nothing closer to 720p for this video.", QualityNote.of(Quality.P720, 640, 360))
    }
    @Test fun aVertical720pFileIs720p() {
        assertNull(QualityNote.of(Quality.P720, 720, 1280)); assertEquals("720p", QualityNote.label(720, 1280))
    }
    @Test fun aWideFilmBetweenStepsSaysNothing() {
        assertNull(QualityNote.of(Quality.P1080, 1920, 800))
        assertEquals("Downloaded 720p: YouTube offered nothing closer to 1080p for this video.", QualityNote.of(Quality.P1080, 1280, 720))
    }
    @Test fun unknownSizeOrLowestStepSaysNothing() {
        assertNull(QualityNote.of(Quality.P720, null, 360)); assertNull(QualityNote.of(Quality.P360, 426, 240))
    }
}
