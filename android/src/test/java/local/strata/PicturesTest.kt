package local.strata

import org.junit.Assert.*
import org.junit.Test

class PicturesTest{
    @Test fun streaming(){
        val first="![甲](asset:img_001)"
        for(i in 1 until first.length)
            assertEquals("正文",segments("正文"+first.take(i),true).joinToString(""){it.text})
        val body="正文"+first+"![乙](asset:img_002)结尾"
        val parts=segments(body,false)
        assertEquals(listOf("正文","甲","乙","结尾"),parts.map{it.text})
        assertEquals(listOf("asset:img_001","asset:img_002"),parts.mapNotNull{it.asset})
        assertEquals(parts,segments(body,true))
        val code="```md\n"+first+"\n```"
        assertEquals(listOf(Segment(code)),segments(code,false))
    }
}
