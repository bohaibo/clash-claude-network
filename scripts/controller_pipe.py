"""Windows named-pipe transport and HTTP response framing for the local controller."""
import time


def _http_response_complete(response):
 header,sep,body=response.partition(b'\r\n\r\n')
 if not sep:return False
 lines=header.split(b'\r\n')
 status=lines[0].split()
 code=status[1] if len(status)>1 else b''
 if code in (b'204',b'304') or code.startswith(b'1'):return True
 headers={}
 for line in lines[1:]:
  k,c,v=line.partition(b':')
  if c:headers[k.strip().lower()]=v.strip().lower()
 if b'chunked' in headers.get(b'transfer-encoding',b''):
  pos=0
  while True:
   end=body.find(b'\r\n',pos)
   if end==-1:return False
   size_part=body[pos:end].split(b';',1)[0].strip()
   if not size_part:return False
   try:size=int(size_part,16)
   except ValueError:return False
   pos=end+2
   if size==0:return body.find(b'\r\n',pos)!=-1 or body[pos:]==b''
   if len(body)<pos+size+2:return False
   pos+=size+2
 if b'content-length' in headers:
  try:return len(body)>=int(headers[b'content-length'])
  except ValueError:return False
 return False

def _pipe_request(pipe_path,request,timeout=15.0):
 import ctypes
 from ctypes import wintypes
 class _OVERLAPPED(ctypes.Structure):
  _fields_=[('Internal',ctypes.c_size_t),('InternalHigh',ctypes.c_size_t),
            ('Offset',wintypes.DWORD),('OffsetHigh',wintypes.DWORD),('hEvent',wintypes.HANDLE)]
 k32=ctypes.WinDLL('kernel32',use_last_error=True)
 k32.CreateFileW.argtypes=[wintypes.LPCWSTR,wintypes.DWORD,wintypes.DWORD,ctypes.c_void_p,wintypes.DWORD,wintypes.DWORD,wintypes.HANDLE]
 k32.CreateFileW.restype=wintypes.HANDLE
 k32.WaitNamedPipeW.argtypes=[wintypes.LPCWSTR,wintypes.DWORD]
 k32.WaitNamedPipeW.restype=wintypes.BOOL
 k32.CreateEventW.argtypes=[ctypes.c_void_p,wintypes.BOOL,wintypes.BOOL,wintypes.LPCWSTR]
 k32.CreateEventW.restype=wintypes.HANDLE
 k32.ResetEvent.argtypes=[wintypes.HANDLE];k32.ResetEvent.restype=wintypes.BOOL
 k32.WriteFile.argtypes=[wintypes.HANDLE,ctypes.c_void_p,wintypes.DWORD,ctypes.POINTER(wintypes.DWORD),ctypes.POINTER(_OVERLAPPED)]
 k32.WriteFile.restype=wintypes.BOOL
 k32.ReadFile.argtypes=[wintypes.HANDLE,ctypes.c_void_p,wintypes.DWORD,ctypes.POINTER(wintypes.DWORD),ctypes.POINTER(_OVERLAPPED)]
 k32.ReadFile.restype=wintypes.BOOL
 k32.WaitForSingleObject.argtypes=[wintypes.HANDLE,wintypes.DWORD];k32.WaitForSingleObject.restype=wintypes.DWORD
 k32.GetOverlappedResult.argtypes=[wintypes.HANDLE,ctypes.POINTER(_OVERLAPPED),ctypes.POINTER(wintypes.DWORD),wintypes.BOOL]
 k32.GetOverlappedResult.restype=wintypes.BOOL
 k32.CancelIoEx.argtypes=[wintypes.HANDLE,ctypes.POINTER(_OVERLAPPED)];k32.CancelIoEx.restype=wintypes.BOOL
 k32.CloseHandle.argtypes=[wintypes.HANDLE];k32.CloseHandle.restype=wintypes.BOOL
 INVALID_HANDLE=ctypes.c_void_p(-1).value
 deadline=time.monotonic()+max(0.1,float(timeout))
 handle=INVALID_HANDLE
 while True:
  handle=k32.CreateFileW(pipe_path,0xC0000000,0,None,3,0x40000000,None)
  if handle!=INVALID_HANDLE:break
  err=ctypes.get_last_error()
  rem=int((deadline-time.monotonic())*1000)
  if err==231 and rem>0:
   k32.WaitNamedPipeW(pipe_path,min(500,rem))
   continue
  if err==231:raise TimeoutError('Mihomo control pipe busy')
  raise ctypes.WinError(err)
 event=k32.CreateEventW(None,True,False,None)
 if not event:
  err=ctypes.get_last_error();k32.CloseHandle(handle);raise ctypes.WinError(err)
 def wait_io(ov,transferred,op):
  rem=int((deadline-time.monotonic())*1000)
  if rem<=0:
   k32.CancelIoEx(handle,ctypes.byref(ov));k32.GetOverlappedResult(handle,ctypes.byref(ov),ctypes.byref(transferred),True)
   raise TimeoutError(f'Mihomo control pipe {op} timed out')
  state=k32.WaitForSingleObject(event,rem)
  if state==258:
   k32.CancelIoEx(handle,ctypes.byref(ov));k32.GetOverlappedResult(handle,ctypes.byref(ov),ctypes.byref(transferred),True)
   raise TimeoutError(f'Mihomo control pipe {op} timed out')
  if state!=0:
   k32.CancelIoEx(handle,ctypes.byref(ov));k32.GetOverlappedResult(handle,ctypes.byref(ov),ctypes.byref(transferred),True)
   raise OSError(f'Mihomo control pipe wait failed ({state})')
 try:
  ov=_OVERLAPPED(hEvent=event)
  offset=0
  while offset<len(request):
   chunk=request[offset:]
   k32.ResetEvent(event);ov.Offset=0;ov.OffsetHigh=0
   written=wintypes.DWORD(0)
   if not k32.WriteFile(handle,chunk,len(chunk),ctypes.byref(written),ctypes.byref(ov)):
    err=ctypes.get_last_error()
    if err!=997:raise ctypes.WinError(err)
    wait_io(ov,written,'write')
    if not k32.GetOverlappedResult(handle,ctypes.byref(ov),ctypes.byref(written),False):
     raise ctypes.WinError(ctypes.get_last_error())
   if written.value==0:raise OSError('Mihomo control pipe write returned 0 bytes')
   offset+=written.value
  response=b''
  buf=ctypes.create_string_buffer(65536)
  while not _http_response_complete(response):
   k32.ResetEvent(event);ov.Offset=0;ov.OffsetHigh=0
   read_bytes=wintypes.DWORD(0)
   if not k32.ReadFile(handle,buf,65536,ctypes.byref(read_bytes),ctypes.byref(ov)):
    err=ctypes.get_last_error()
    if err==109:break
    if err==234:
     response+=buf.raw[:read_bytes.value];continue
    if err!=997:raise ctypes.WinError(err)
    wait_io(ov,read_bytes,'read')
    if not k32.GetOverlappedResult(handle,ctypes.byref(ov),ctypes.byref(read_bytes),False):
     err2=ctypes.get_last_error()
     if err2==109:break
     if err2!=234:raise ctypes.WinError(err2)
   if read_bytes.value==0:break
   response+=buf.raw[:read_bytes.value]
  return response
 finally:
  k32.CloseHandle(event);k32.CloseHandle(handle)
