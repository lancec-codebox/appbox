package io.ref12.medusa.store

import java.util.Base64

class Part(val number: Int, val offset: Long, val length: Int)
class BlockRange(val index: Int, val start: Long, val endInclusive: Long) { val length: Long get() = endInclusive - start + 1 }

/** How a file is cut for R2 (S3 multipart parts) and for Azure (blocks). Pure arithmetic. */
object Plans {
    const val PART = 16 * 1024 * 1024
    const val PULL_BLOCK = 100L * 1024 * 1024
    const val DIRECT_BLOCK = 8L * 1024 * 1024

    fun needsMultipart(size: Long) = size > PART

    /** 16 MiB parts numbered from 1; the last one may be short. */
    fun parts(size: Long): List<Part> {
        val out = ArrayList<Part>(); var off = 0L; var n = 1
        while (off < size) { val len = minOf(PART.toLong(), size - off).toInt(); out.add(Part(n++, off, len)); off += len }
        return out
    }

    /** Ranges of [block] bytes; endInclusive is what x-ms-source-range wants. */
    fun blocks(size: Long, block: Long): List<BlockRange> {
        val out = ArrayList<BlockRange>(); var off = 0L; var i = 0
        while (off < size) { val end = minOf(off + block, size) - 1; out.add(BlockRange(i++, off, end)); off = end + 1 }
        return out
    }

    /** Deterministic ids (base64 of "blk-00000"): equal length for every block of a blob, as Azure requires. */
    fun blockId(i: Int): String = Base64.getEncoder().encodeToString("blk-%05d".format(i).toByteArray())
}
