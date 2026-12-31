package local.strata

import org.junit.Assert.*
import org.junit.Test
import org.json.JSONObject
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import kotlinx.coroutines.runBlocking

class AttachmentTests {
    @Test fun screenshotReceiptIsMetadataOnly(){
        val hash="a".repeat(64)
        val name="strata-web-$hash.jpg"
        val m=JSONObject().put("name",name).put("sha256",hash).put("size",69493L)
            .put("version","B".repeat(64)).put("path","C:\\Users\\Test\\StrataBluetooth\\Shared\\$name")
        val data=screenshotMetadata(m,"paired")
        assertEquals("paired",data.getString("peer"))
        assertFalse(data.has("received"))
        assertFalse(autoImage(Approval.MANUAL,true,69493L))
        assertTrue(autoImage(Approval.SMART,true,69493L))
        assertTrue(runCatching{screenshotMetadata(m,"")}.isFailure)
        assertTrue(runCatching{screenshotMetadata(JSONObject(m.toString()).put("size",0),"paired")}.isFailure)
        assertTrue(runCatching{screenshotMetadata(m.put("sha256","c".repeat(64)),"paired")}.isFailure)
    }
    @Test fun mcpDefaultsAndExplicitOverrides(){
        assertTrue(shouldRequestMcp(true,null))
        assertFalse(shouldRequestMcp(true,false))
        assertTrue(shouldRequestMcp(true,true))
        assertFalse(shouldRequestMcp(false,true))
    }
    @Test fun pythonLeasesExpireAndStayScoped(){
        val leases=PythonLeases()
        val task=PythonMode.TASK
        assertFalse(leases.allowed("a","one",task,0))
        leases.grant("a","one",task,0)
        assertTrue(leases.allowed("a","one",task,1))
        assertEquals(1799999L,leases.remaining("a","one",task,1))
        assertEquals(0L,leases.remaining("a","other",task,1))
        assertEquals(0L,leases.remaining("a","one",PythonMode.BLOCK,1))
        assertFalse(leases.allowed("b","one",task,1))
        assertFalse(leases.allowed("a","two",task,1))
        assertFalse(leases.allowed("a","one",PythonMode.BLOCK,1))
        assertFalse(leases.allowed("a","one",PythonMode.ONCE,1))
        assertFalse(leases.allowed("a","one",task,1800000L))
        leases.finish("one")
        assertFalse(leases.allowed("a","one",task,1))
        leases.grant("a","one",PythonMode.TIMED,0)
        assertTrue(leases.allowed("a","two",PythonMode.TIMED,9))
        assertFalse(leases.allowed("a","two",PythonMode.TIMED,1800000L))
        leases.revoke("a")
        assertFalse(leases.allowed("a","two",PythonMode.TIMED,9))
        assertTrue(leases.allowed("a","two",PythonMode.ALWAYS,9))
    }
    @Test fun globalAutoAloneDoesNotGrantSystemPython(){
        Approval.entries.forEach { assertTrue(askBefore(it,"pc_system_python",null)) }
    }
    @Test fun newTextRequiresExplicitApprovalEvenInAutoMode(){
        Approval.entries.forEach { assertTrue(askBefore(it,"pc_request_write",null)) }
    }
    @Test fun volumeAccessAndImageApproval(){
        assertEquals(listOf("DCIM","Camera"),safeStorageParts("DCIM/Camera"))
        assertEquals(listOf("Android","media"),safeStorageParts("Android/media"))
        for(path in listOf("Android/data/other","Android/OBB","../secret","/system","Android/../data",".android_secure")){
            assertTrue(runCatching { safeStorageParts(path) }.isFailure)
        }
        assertTrue(askBefore(Approval.SMART,"phone_files","view_image"))
        assertTrue(askBefore(Approval.MANUAL,"phone_files","view_image"))
        assertFalse(askBefore(Approval.AUTO,"phone_files","view_image"))
    }
    @Test fun imageApprovalIsSingleUseAndBoundToScopeAndComputer(){
        Client.linkState=LinkState.CONNECTED
        Client.peer="pc-A"
        try{
            fun ticket()=JSONObject(PhoneVision.queue("primary","ref","jpeg")).getString("visionTicket")
            val token=ticket()
            assertEquals("jpeg",PhoneVision.take(token,"primary")?.url)
            assertNull(PhoneVision.take(token,"primary"))
            assertNull(PhoneVision.take(ticket(),"other"))
            val other=ticket()
            Client.peer="pc-B"
            assertNull(PhoneVision.take(other,"primary"))
            val stale=ticket()
            Client.lost()
            assertNull(PhoneVision.take(stale,"primary"))
        }finally{Client.lost()}
    }
    @Test fun decisions() {
        for (mode in Approval.entries) assertTrue(askBefore(mode,"ask_user",null))
        assertTrue(askBefore(Approval.MANUAL,"phone_files","list"))
        assertFalse(askBefore(Approval.SMART,"phone_files","list"))
        assertFalse(askBefore(Approval.SMART,"phone_files","search"))
        assertTrue(askBefore(Approval.SMART,"phone_files","read"))
        assertTrue(askBefore(Approval.SMART,"phone_files",null))
        assertTrue(askBefore(Approval.SMART,"calendar_create",null))
        assertTrue(askBefore(Approval.SMART,"clipboard_tool",null))
        assertFalse(askBefore(Approval.AUTO,"calendar_create",null))
        assertFalse(askBefore(Approval.SMART,"pc_files",null))
        assertTrue(askBefore(Approval.MANUAL,"pc_files",null))
    }

    @Test fun automaticTransferRequiresExplicitOptInAndBoundedSize() {
        assertFalse(autoImage(Approval.MANUAL,true,1))
        assertTrue(autoImage(Approval.SMART,true,2097152))
        assertFalse(autoImage(Approval.SMART,true,2097153))
        assertFalse(autoImage(Approval.AUTO,true,-1))
        assertFalse(autoImage(Approval.AUTO,false,1024))
        assertTrue(autoImage(Approval.AUTO,true,16777216))
        assertFalse(autoImage(Approval.AUTO,true,16777217))
    }

    @Test fun referenceAndHistory() {
        val ref="asset:ref_"+"a".repeat(32)
        assertTrue(validRef(ref))
        for(v in listOf("asset:img_D:/photo.jpg",ref+"/file","asset:ref_fake","file:///C:/img.png"))
            assertFalse(validRef(v))
        assertTrue(matchesRevision("a","a",4,4))
        assertFalse(matchesRevision("a","b",4,4))
        assertFalse(matchesRevision("a","a",4,5))
        assertFalse(matchesRevision("","",0,0))
        assertTrue(referenceError("STALE_FILE").contains("失效"))
        assertTrue(referenceError("ACCESS_DENIED").contains("共享"))
    }

    @Test fun negotiatedRootsDoNotSurviveReconnect() = runBlocking {
        Client.ready(Wire(ByteArrayInputStream(byteArrayOf()),ByteArrayOutputStream())) {}
        Client.peer="pc"
        Client.receive(Frame("done","x",JSONObject("""{"models":["q"],"attachmentRoots":["E:/shared"]}"""),byteArrayOf()))
        assertEquals(listOf("E:/shared"),Client.roots)
        Client.lost()
        assertNull(Client.roots)
        assertEquals("",Client.peer)
        Client.ready(Wire(ByteArrayInputStream(byteArrayOf()),ByteArrayOutputStream())) {}
        Client.receive(Frame("done","x",JSONObject("""{"models":["q"]}"""),byteArrayOf()))
        assertNull(Client.roots)
        Client.lost()
    }
}
