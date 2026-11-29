"""Windows token checks and ConPTY. No logon, elevation, or persistent changes."""
import ctypes as c
from ctypes import wintypes as w
import os
import pathlib

# BEGIN_RETAINED_CUSTODY_CORE
"""Internal retained SSH custody. No OS effects until a registered start().

Native calls belong to dedicated retained threads, never asyncio's executor.
The adapter is receiver-selected; observations cannot confer authority.
"""
import asyncio
from collections import deque
from dataclasses import dataclass
import math
import threading
import time


@dataclass(frozen=True)
class Policy:
    output_bytes: int = 1048576
    input_bytes: int = 65536
    chunk_bytes: int = 16384
    native_limit: int = 8
    stall_seconds: float = 30
    final_seconds: float = 30
    observer_seconds: float = 10

    def __post_init__(self):
        maxima = (1048576, 65536, 16384, 8, 30, 30, 10)
        for value, maximum in zip(self.__dict__.values(), maxima):
            if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value) or not 0 < value <= maximum:
                raise ValueError('Invalid receiver custody policy')
        for value in (self.output_bytes, self.input_bytes, self.chunk_bytes, self.native_limit):
            if type(value) is not int: raise ValueError('Integer capacity required')
        if self.chunk_bytes > min(self.output_bytes, self.input_bytes):
            raise ValueError('Chunk exceeds queue capacity')


class Sealed(RuntimeError): pass


class Reservation:
    def __init__(self, pool): self.pool, self.released = pool, False
    def release(self):
        if not self.released:
            self.pool.used -= 1
            self.released = True


class Reservations:
    """Event-loop-owned exact reservations; denied acquisition returns none."""
    def __init__(self, limit=8): self.limit, self.used = limit, 0
    def acquire(self):
        if self.used >= self.limit: raise PermissionError('Channel limit reached')
        result = Reservation(self)
        self.used += 1
        return result


class Registry:
    def __init__(self, policy=None, clock=time.monotonic, thread_factory=threading.Thread):
        self.policy, self.clock, self.thread_factory = policy or Policy(), clock, thread_factory
        self.entries = {}

    def allocate(self, identity, adapter, spec):
        if identity in self.entries: raise ValueError('Duplicate custody identity')
        if len(self.entries) >= 1024: raise PermissionError('Retained PTY record capacity reached')
        if sum(not p.native_retired for p in self.entries.values()) >= self.policy.native_limit:
            raise PermissionError('Worker native PTY limit reached')
        result = Custody(self, identity, adapter, spec)
        self.entries[identity] = result
        return result

    def reap(self):
        # Event-loop only; no native effects. Unknown custody is never removed.
        for identity, pty in tuple(self.entries.items()):
            if pty.reapable(): del self.entries[identity]


class Custody:
    ROLES = ('create', 'reader', 'writer', 'resize', 'watch', 'retire')

    def __init__(self, registry, identity, adapter, spec):
        self.registry, self.identity, self.adapter, self.spec = registry, identity, adapter, spec
        self.policy, self.clock = registry.policy, registry.clock
        self.cv = threading.Condition()
        self.gate = threading.Event()
        self.threads, self.done, self.calls, self.returned_calls = {}, set(), {}, {}
        self.started = self.startup_failed = self.creation_done = self.ready = False
        self.sealed = self.discard = self.normal = self.peer_eof = False
        self.native_retired = self.delivered = self.protocol_terminal = False
        self.native_failed = False
        self.reader_enabled = self.input_eof = False
        self.errors = []
        self.out, self.inputs, self.resizes = deque(), deque(), deque()
        self.out_bytes = self.input_bytes = self.forwarding = 0
        self.full_since = self.final_deadline = None
        self.process = ('not_created', None)

    def _error(self, stage, exc=None, native=False):
        with self.cv:
            # Fixed stage + error integer only; never retain command/exception text.
            error = (stage, getattr(exc, 'winerror', None))
            if error not in self.errors: self.errors.append(error)
            self.native_failed |= native
            self.cv.notify_all()

    def _call(self, stage, function, open_only=False):
        with self.cv:
            if open_only and self.sealed: raise Sealed('Native admission sealed')
            self.calls[stage] = self.calls.get(stage, 0) + 1
        try: return function()
        finally:
            with self.cv:
                self.calls[stage] -= 1
                if not self.calls[stage]: del self.calls[stage]
                self.returned_calls[stage] = self.returned_calls.get(stage, 0) + 1
                self.cv.notify_all()

    def output_ready(self):
        with self.cv: self.reader_enabled = True; self.cv.notify_all()

    def start(self):
        with self.cv:
            if self.started: return
            self.started = True
        try:
            # Start all execution capacity behind a closed gate before effects.
            for role in self.ROLES:
                thread = self.registry.thread_factory(target=self._run, args=(role,),
                    name='bird-pty-' + role, daemon=False)
                self.threads[role] = thread
                thread.start()
        except BaseException:
            with self.cv:
                self.startup_failed = self.creation_done = self.sealed = self.discard = True
                self.done.update(set(self.ROLES) - {r for r, t in self.threads.items() if t.ident is not None})
            self._error('THREAD_START')
        finally: self.gate.set()

    def _run(self, role):
        self.gate.wait()
        try:
            if not self.startup_failed: getattr(self, '_' + role)()
        except BaseException as exc:
            self._error(role.upper(), exc, native=True)
            self.begin_retirement('io_failure')
        finally:
            with self.cv:
                self.done.add(role)
                self.cv.notify_all()

    def _create(self):
        try:
            self.adapter.create(self.spec, self._call, self.output_ready)
            with self.cv: self.ready = not self.sealed
        except Sealed: pass
        except BaseException as exc:
            self._error('CREATION', exc)
            self.begin_retirement('creation_failure')
        finally:
            with self.cv:
                self.creation_done = True
                self.cv.notify_all()
            if not self.ready: self.begin_retirement('creation_failure')

    def begin_retirement(self, reason):
        with self.cv:
            if reason == 'normal_exit' and not self.sealed:
                self.normal = True
                self.final_deadline = self.clock() + self.policy.final_seconds
            elif reason != 'normal_exit':
                self.normal = False
                self.discard = True
                self.out.clear(); self.out_bytes = 0
            self.sealed = True
            while self.inputs:
                _, result = self.inputs.popleft()
                result['error'] = True; result['done'] = True
            self.input_bytes = 0
            while self.resizes:
                _, _, result = self.resizes.popleft()
                result['error'] = True; result['done'] = True
            self.cv.notify_all()

    def _wait_creation(self):
        with self.cv:
            while not self.creation_done: self.cv.wait(.05)

    def _reader(self):
        with self.cv:
            while not self.reader_enabled and not self.creation_done: self.cv.wait(.05)
            if not self.adapter.output_available():
                self.peer_eof = True
                return
        while True:
            data = self._call('read', lambda: self.adapter.read(self.policy.chunk_bytes))
            if not data:
                with self.cv: self.peer_eof = True; self.cv.notify_all()
                return
            if len(data) > self.policy.chunk_bytes: raise ValueError('Native read exceeded budget')
            with self.cv:
                while not self.discard and self.out_bytes + len(data) > self.policy.output_bytes:
                    if self.full_since is None: self.full_since = self.clock()
                    self._deadlines_locked()
                    if self.discard: break
                    self.cv.wait(.05)
                if not self.discard:
                    self.out.append(data); self.out_bytes += len(data)
                self.cv.notify_all()

    def _writer(self):
        self._wait_creation()
        while True:
            with self.cv:
                while not self.inputs and not self.sealed and not self.input_eof: self.cv.wait(.05)
                if self.sealed: return
                if not self.inputs and self.input_eof:
                    close_input = True
                else: close_input = False
                if close_input: data = result = None
                else:
                    data, result = self.inputs.popleft(); self.input_bytes -= len(data)
                self.cv.notify_all()
            if close_input:
                # Byte-stream exec closes only its private stdin writer after
                # all queued writes return. ConPTY exec retains its existing
                # console semantics; closing that pipe would cancel the console.
                if self.spec[3] is None or (len(self.spec) == 5 and self.spec[4] == 'pipe-exec'):
                    self._call('close_input', self.adapter.close_input)
                return
            try: self._call('write', lambda: self.adapter.write(data), open_only=True)
            except Sealed: result['error'] = True
            except BaseException as exc:
                result['error'] = True
                self._error('WRITE', exc, native=True)
                self.begin_retirement('io_failure')
            finally:
                with self.cv: result['done'] = True; self.cv.notify_all()

    def _resize(self):
        self._wait_creation()
        while True:
            with self.cv:
                while not self.resizes and not self.sealed: self.cv.wait(.05)
                if self.sealed: return
                width, height, result = self.resizes.popleft()
            try: self._call('resize', lambda: self.adapter.resize(width, height), open_only=True)
            except Sealed: result['error'] = True
            except BaseException as exc:
                result['error'] = True
                self._error('RESIZE', exc, native=True)
                self.begin_retirement('io_failure')
            finally:
                with self.cv: result['done'] = True; self.cv.notify_all()

    def _deadlines_locked(self):
        now = self.clock()
        if self.final_deadline is not None and not self.delivered and now >= self.final_deadline:
            self._error('OUTPUT_DRAIN_INCOMPLETE')
            self.begin_retirement('io_failure')
        elif self.full_since is not None and now - self.full_since >= self.policy.stall_seconds:
            self._error('OUTPUT_STALLED')
            self.begin_retirement('io_failure')

    def _watch(self):
        self._wait_creation()
        while True:
            with self.cv:
                self._deadlines_locked()
                if self.protocol_terminal and (self.native_retired or 'retire' in self.done): return
                poll = self.ready and not self.sealed
            if poll:
                try:
                    state = self._call('poll', self.adapter.poll, open_only=True)
                    with self.cv: self.process = state
                    if state[0] == 'exited': self.begin_retirement('normal_exit')
                except Sealed: pass
                except BaseException as exc:
                    self._error('PROCESS_OBSERVATION', exc, native=True)
                    self.begin_retirement('io_failure')
            with self.cv: self.cv.wait(.025)

    def _retire(self):
        with self.cv:
            while not self.sealed: self.cv.wait(.05)
            while not self.creation_done or 'resize' not in self.done or self.calls.get('poll'):
                self.cv.wait(.05)
        # No creation, resume, resize, or external process query can now enter.
        should_stop = True
        try:
            root_done, job_done, code = self._call('observe', self.adapter.observe)
            should_stop = not (root_done and job_done)
        except BaseException as exc: self._error('PRE_STOP_OBSERVATION', exc, native=True)
        if should_stop:
            try: self._call('terminate', self.adapter.terminate)
            except BaseException as exc: self._error('TERMINATE_JOB', exc, native=True)
        try: self._call('close_pty', self.adapter.close_pty)
        except BaseException as exc: self._error('CLOSE_PTY', exc, native=True)
        while True:
            try:
                root_done, job_done, code = self._call('observe', self.adapter.observe)
                with self.cv:
                    if root_done and code is not None: self.process = ('exited', code)
            except BaseException as exc:
                self._error('RETIRE_OBSERVATION', exc, native=True)
                return # Preserve handles and capacity; do not retry uncertain query.
            with self.cv:
                io_done = {'reader', 'writer', 'resize'} <= self.done and not self.calls
                if root_done and job_done and io_done: break
                self.cv.wait(.025)
        if self.native_failed: return
        try:
            self._call('release', self.adapter.release_handles)
            with self.cv:
                self.native_retired = True
                self.cv.notify_all()
        except BaseException as exc: self._error('HANDLE_RELEASE', exc, native=True)

    def _pure_retirement(self):
        # Thread-start failure happened behind the gate: adapter has no effects.
        if self.startup_failed and set(self.ROLES) <= self.done:
            self.native_retired = True

    def snapshot(self):
        with self.cv:
            self._pure_retirement()
            return {'ready': self.ready, 'creation_done': self.creation_done,
                'native_retired': self.native_retired, 'delivered': self.delivered,
                'terminal': self.protocol_terminal, 'discard': self.discard,
                'process': self.process, 'errors': tuple(self.errors),
                'queued_output': self.out_bytes, 'queued_input': self.input_bytes,
                'calls': tuple(self.calls), 'returned_calls': tuple(self.returned_calls.items()), 'done': frozenset(self.done)}

    def reapable(self):
        with self.cv:
            self._pure_retirement()
            return (self.native_retired and self.protocol_terminal and not self.forwarding and
                set(self.ROLES) <= self.done and not self.out and not self.inputs and not self.resizes)

    async def observe_creation(self, timeout=10):
        if not math.isfinite(timeout) or not 0 < timeout <= self.policy.observer_seconds: raise ValueError('Invalid observer bound')
        deadline = self.clock() + timeout
        while not self.snapshot()['creation_done'] and self.clock() < deadline: await asyncio.sleep(.01)
        return self.snapshot()

    async def read_chunk(self):
        while True:
            with self.cv:
                if self.discard: raise RuntimeError('Output incomplete')
                if self.out:
                    data = self.out.popleft(); self.out_bytes -= len(data)
                    self.full_since = None
                    self.cv.notify_all()
                    return data
                if 'reader' in self.done:
                    if not self.peer_eof: raise RuntimeError('Output observation unknown')
                    return b''
            await asyncio.sleep(.01)

    async def _operation(self, queue, value, size=0):
        result = {'done': False, 'error': False}
        while True:
            with self.cv:
                if self.sealed or (queue is self.inputs and self.input_eof): raise Sealed('Input admission sealed')
                if (queue is self.inputs and self.input_bytes + size <= self.policy.input_bytes) or (queue is self.resizes and not queue):
                    queue.append((*value, result))
                    if queue is self.inputs: self.input_bytes += size
                    self.cv.notify_all()
                    break
            await asyncio.sleep(.01)
        while True:
            with self.cv:
                if result['done']:
                    if result['error']: raise Sealed('Native operation failed/sealed')
                    return
            await asyncio.sleep(.01)

    async def write_chunk(self, data):
        if type(data) is not bytes or not 0 < len(data) <= self.policy.chunk_bytes: raise ValueError('Invalid bounded input')
        await self._operation(self.inputs, (data,), len(data))

    def finish_input(self):
        with self.cv: self.input_eof = True; self.cv.notify_all()

    async def resize(self, width, height):
        if type(width) is not int or type(height) is not int or not (1 <= width <= 500 and 1 <= height <= 300):
            raise ValueError('Invalid PTY size')
        await self._operation(self.resizes, (width, height))

    def forward_enter(self):
        with self.cv:
            if self.discard or self.protocol_terminal or self.forwarding: raise Sealed('Output forwarding denied')
            self.forwarding = 1

    def forward_returned(self):
        with self.cv:
            if self.forwarding != 1: raise RuntimeError('Forward ledger mismatch')
            self.forwarding = 0; self.cv.notify_all()

    def output_delivered(self):
        with self.cv:
            self._deadlines_locked()
            if self.discard or self.errors or not self.peer_eof or 'reader' not in self.done or self.out or self.forwarding:
                raise RuntimeError('Output not complete')
            self.delivered = True; self.cv.notify_all()

    def terminal(self):
        with self.cv:
            self.protocol_terminal = True
            if not self.delivered:
                self.begin_retirement('disconnect')
            self.cv.notify_all()

# END_RETAINED_CUSTODY_CORE

k = c.WinDLL('kernel32', use_last_error=True)
a = c.WinDLL('advapi32', use_last_error=True)
H = w.HANDLE
SIZE = c.c_size_t

def api(lib, name, result, *args):
    f = getattr(lib, name)
    f.restype, f.argtypes = result, args
    return f

close = api(k, 'CloseHandle', w.BOOL, H)
current = api(k, 'GetCurrentProcess', H)
open_token = api(a, 'OpenProcessToken', w.BOOL, H, w.DWORD, c.POINTER(H))
token_info = api(a, 'GetTokenInformation', w.BOOL, H, c.c_int, c.c_void_p, w.DWORD, c.POINTER(w.DWORD))
sid_text = api(a, 'ConvertSidToStringSidW', w.BOOL, c.c_void_p, c.POINTER(w.LPWSTR))
local_free = api(k, 'LocalFree', H, H)

def check(ok):
    if not ok:
        raise c.WinError(c.get_last_error())
    return ok

def token_identity(process=None):
    token = H()
    check(open_token(process or current(), 8, c.byref(token)))
    try:
        size = w.DWORD()
        elevated = w.DWORD()
        check(token_info(token, 20, c.byref(elevated), c.sizeof(elevated), c.byref(size)))
        if elevated.value:
            raise PermissionError('SSH requires an unelevated ordinary-user token')
        token_info(token, 1, None, 0, c.byref(size))
        buf = c.create_string_buffer(size.value)
        check(token_info(token, 1, buf, len(buf), c.byref(size)))
        value = w.LPWSTR()
        check(sid_text(c.cast(buf, c.POINTER(c.c_void_p))[0], c.byref(value)))
        try:
            sid = value.value
        finally:
            local_free(c.cast(value, H))
        if sid in ('S-1-5-18', 'S-1-5-19', 'S-1-5-20'):
            raise PermissionError('Service identities cannot serve SSH')
        session = w.DWORD(); kind = w.DWORD()
        check(token_info(token, 12, c.byref(session), c.sizeof(session), c.byref(size)))
        check(token_info(token, 8, c.byref(kind), c.sizeof(kind), c.byref(size)))
        if kind.value != 1: raise PermissionError('Primary token required')
        token_info(token, 25, None, 0, c.byref(size))
        label = c.create_string_buffer(size.value)
        check(token_info(token, 25, label, len(label), c.byref(size)))
        text = w.LPWSTR()
        check(sid_text(c.cast(label,c.POINTER(c.c_void_p))[0],c.byref(text)))
        try: integrity = int(text.value.rsplit('-',1)[1])
        finally: local_free(c.cast(text,H))
        if integrity > 8192: raise PermissionError('Medium-or-lower integrity required')
        # TOKEN_STATISTICS begins with TokenId followed by AuthenticationId.
        token_info(token, 10, None, 0, c.byref(size))
        stats = c.create_string_buffer(size.value)
        check(token_info(token, 10, stats, len(stats), c.byref(size)))
        return {'sid':sid,'session':session.value,'integrity':integrity,'logon':stats.raw[8:16].hex(),'type':kind.value}
    finally:
        close(token)

def ordinary_sid(): return token_identity()['sid']

class Coord(c.Structure):
    _fields_ = [('x', c.c_short), ('y', c.c_short)]

class Startup(c.Structure):
    _fields_ = [('cb', w.DWORD), ('reserved', w.LPWSTR), ('desktop', w.LPWSTR),
                ('title', w.LPWSTR), ('x', w.DWORD), ('y', w.DWORD),
                ('cx', w.DWORD), ('cy', w.DWORD), ('charsX', w.DWORD),
                ('charsY', w.DWORD), ('fill', w.DWORD), ('flags', w.DWORD),
                ('show', w.WORD), ('reservedSize', w.WORD), ('reserved2', c.c_void_p),
                ('stdin', H), ('stdout', H), ('stderr', H)]

class StartupEx(c.Structure):
    _fields_ = [('startup', Startup), ('attributes', c.c_void_p)]

class ProcessInfo(c.Structure):
    _fields_ = [('process', H), ('thread', H), ('pid', w.DWORD), ('tid', w.DWORD)]

class BasicLimit(c.Structure):
    _fields_ = [('processTime', c.c_int64), ('jobTime', c.c_int64), ('flags', w.DWORD),
                ('minWS', SIZE), ('maxWS', SIZE), ('processLimit', w.DWORD),
                ('affinity', SIZE), ('priority', w.DWORD), ('scheduling', w.DWORD)]

class ExtendedLimit(c.Structure):
    _fields_ = [('basic', BasicLimit), ('io', c.c_uint64 * 6),
                ('processMemory', SIZE), ('jobMemory', SIZE), ('peakProcess', SIZE), ('peakJob', SIZE)]

set_handle_information = api(k, 'SetHandleInformation', w.BOOL, H, w.DWORD, w.DWORD)

pipe = api(k, 'CreatePipe', w.BOOL, c.POINTER(H), c.POINTER(H), c.c_void_p, w.DWORD)
create_pty = api(k, 'CreatePseudoConsole', c.c_long, Coord, H, H, w.DWORD, c.POINTER(H))
resize_pty = api(k, 'ResizePseudoConsole', c.c_long, H, Coord)
close_pty = api(k, 'ClosePseudoConsole', None, H)
init_attrs = api(k, 'InitializeProcThreadAttributeList', w.BOOL, c.c_void_p, w.DWORD, w.DWORD, c.POINTER(SIZE))
update_attr = api(k, 'UpdateProcThreadAttribute', w.BOOL, c.c_void_p, w.DWORD, SIZE, c.c_void_p, SIZE, c.c_void_p, c.c_void_p)
delete_attrs = api(k, 'DeleteProcThreadAttributeList', None, c.c_void_p)
create_process = api(k, 'CreateProcessW', w.BOOL, w.LPCWSTR, w.LPWSTR, c.c_void_p, c.c_void_p,
                     w.BOOL, w.DWORD, c.c_void_p, w.LPCWSTR, c.POINTER(StartupEx), c.POINTER(ProcessInfo))
create_job = api(k, 'CreateJobObjectW', H, c.c_void_p, w.LPCWSTR)
set_job = api(k, 'SetInformationJobObject', w.BOOL, H, c.c_int, c.c_void_p, w.DWORD)
kill_job = api(k, 'TerminateJobObject', w.BOOL, H, w.UINT)
assign_job = api(k, 'AssignProcessToJobObject', w.BOOL, H, H)
open_process = api(k, 'OpenProcess', H, w.DWORD, w.BOOL, w.DWORD)
query_image = api(k, 'QueryFullProcessImageNameW', w.BOOL, H, w.DWORD, w.LPWSTR, c.POINTER(w.DWORD))
read_file = api(k, 'ReadFile', w.BOOL, H, c.c_void_p, w.DWORD, c.POINTER(w.DWORD), c.c_void_p)
write_file = api(k, 'WriteFile', w.BOOL, H, c.c_void_p, w.DWORD, c.POINTER(w.DWORD), c.c_void_p)
wait = api(k, 'WaitForSingleObject', w.DWORD, H, w.DWORD)
exit_code = api(k, 'GetExitCodeProcess', w.BOOL, H, c.POINTER(w.DWORD))
resume = api(k, 'ResumeThread', w.DWORD, H)
duplicate = api(k, 'DuplicateHandle', w.BOOL, H, H, H, c.POINTER(H), w.DWORD, w.BOOL, w.DWORD)

def duplicate_handle(handle):
    result = H()
    check(duplicate(current(),handle,current(),c.byref(result),0,False,2))
    return result

class ProcessJob:
    """Fixture containment. Child must still be waiting for its first input."""
    def __init__(self, pid, expected_image):
        self.job = H()
        process = check(open_process(0x1101, False, pid))
        try:
            buf=c.create_unicode_buffer(32768);size=w.DWORD(len(buf))
            check(query_image(process,0,buf,c.byref(size)))
            if os.path.normcase(buf.value)!=os.path.normcase(str(expected_image)) or token_identity(process)!=token_identity():
                raise PermissionError('Fixture child identity mismatch')
            self.job=H(check(create_job(None,None)))
            limits=ExtendedLimit();limits.basic.flags=0x2000
            check(set_job(self.job,9,c.byref(limits),c.sizeof(limits)))
            check(assign_job(self.job,process))
        except BaseException:
            self.close();raise
        finally:close(process)

    def close(self):
        if self.job:close(self.job);self.job=H()

class FileInfo(c.Structure):
    _fields_ = [('attributes', w.DWORD), ('creation', w.FILETIME), ('access', w.FILETIME),
                ('write', w.FILETIME), ('volume', w.DWORD), ('highSize', w.DWORD),
                ('lowSize', w.DWORD), ('links', w.DWORD), ('highIndex', w.DWORD), ('lowIndex', w.DWORD)]

create_file = api(k, 'CreateFileW', H, w.LPCWSTR, w.DWORD, w.DWORD, c.c_void_p, w.DWORD, w.DWORD, H)
file_info = api(k, 'GetFileInformationByHandle', w.BOOL, H, c.POINTER(FileInfo))

class PathCustody:
    """Hold no-delete-share handles on every traversed component.

    Ancestors are locked before descendants, and reparse/hardlink state is
    checked on the held object. Existing files remain pinned until SFTP exit;
    exclusive creation prevents a newly appeared final object being followed.
    """
    def __init__(self): self.handles = {}; self.close_attempts = set()

    def hold(self, path, allow_new_final=False):
        path = pathlib.Path(path)
        for item in (*reversed(path.parents), path):
            name = str(item).casefold()
            if name in self.handles: continue
            if len(self.handles) >= 1024: raise PermissionError('SFTP path handle limit')
            handle = H()
            invalid_handle = H(-1).value
            self.handles[name] = handle # Pure slot allocation before CreateFile.
            handle.value = create_file(str(item), 0x80, 3, None, 3, 0x02200000, None)
            if handle.value == invalid_handle:
                error = c.get_last_error()
                del self.handles[name] # INVALID_HANDLE_VALUE owns no handle.
                if error in (2, 3) and item == path and allow_new_final: return
                raise c.WinError(error)
            try:
                info = FileInfo(); check(file_info(handle, c.byref(info)))
                if info.attributes & 0x400 or (not info.attributes & 0x10 and info.links != 1):
                    raise PermissionError('Reparse points and hardlinks are unavailable')
            except BaseException:
                # Registered first; a failed close stays owned and is not retried.
                self.close_attempts.add(name)
                if close(handle): del self.handles[name]
                raise

    def close(self):
        failed = False
        for name, handle in reversed(tuple(self.handles.items())):
            if name in self.close_attempts:
                failed = True; continue
            self.close_attempts.add(name)
            if close(handle): del self.handles[name]
            else: failed = True
        if failed: raise OSError('SFTP path handle retirement unknown')

class JobAccounting(c.Structure):
    _fields_ = [('user', c.c_int64), ('kernel', c.c_int64), ('period_user', c.c_int64),
        ('period_kernel', c.c_int64), ('faults', w.DWORD), ('total', w.DWORD),
        ('active', w.DWORD), ('terminated', w.DWORD)]

query_job = api(k, 'QueryInformationJobObject', w.BOOL, H, c.c_int, c.c_void_p, w.DWORD, c.POINTER(w.DWORD))
process_times = api(k, 'GetProcessTimes', w.BOOL, H, c.POINTER(w.FILETIME), c.POINTER(w.FILETIME), c.POINTER(w.FILETIME), c.POINTER(w.FILETIME))


class NativePty:
    """Pure construction; all effects run under the retained custody workers."""
    def __init__(self):
        self.handles = {name: H() for name in ('input', 'output', 'child_input', 'child_output', 'job', 'process', 'thread')}
        self.pty = H(); self.pty_closed = self.pty_close_entered = False
        self.close_attempts = set()
        self.attrs = None; self.attrs_initialized = False
        self.identity = None
        self.pipe_exec = False
        self.created_info = ProcessInfo() # Native result storage retained before effects.
        self.termination_call = 'not_entered'
        self.termination_result = self.termination_error = None

    def _close(self, name):
        handle = self._handle(name)
        if not handle: return
        if name in self.close_attempts: raise OSError('Owned handle close already failed')
        self.close_attempts.add(name)
        check(close(handle))
        self.handles[name].value = None
        if name in ('process', 'thread'): setattr(self.created_info, name, None)

    def _handle(self, name):
        # Returned PROCESS_INFORMATION stays authoritative even if later Python
        # bookkeeping fails. Never infer not_created from an uncopied result.
        if name in ('process', 'thread'):
            return getattr(self.created_info, name) or self.handles[name]
        return self.handles[name]

    def create(self, spec, call, output_ready):
        if len(spec) not in (4, 5): raise ValueError('Invalid native shell specification')
        cwd, width, height, command = spec[:4]
        mode = spec[4] if len(spec) == 5 else 'pty'
        if mode not in ('pty', 'pipe-exec') or (mode == 'pipe-exec' and command is None):
            raise ValueError('Invalid native shell mode')
        self.pipe_exec = mode == 'pipe-exec'
        identity = call('token', token_identity, open_only=True)
        def make_pipe(left, right):
            check(pipe(c.byref(self.handles[left]), c.byref(self.handles[right]), None, 0))
        try:
            call('input_pipe', lambda: make_pipe('child_input', 'input'), open_only=True)
            call('output_pipe', lambda: make_pipe('output', 'child_output'), open_only=True)
            output_ready()
            def make_pty():
                hr = create_pty(Coord(width, height), self.handles['child_input'], self.handles['child_output'], 0, c.byref(self.pty))
                if hr < 0: raise OSError('CreatePseudoConsole failed')
            if not self.pipe_exec:
                call('create_pty', make_pty, open_only=True)
            else:
                # Only the two private child ends may be inherited. Parent
                # input/output, Host pipes, token and job handles stay private.
                for name in ('child_input', 'child_output'):
                    call('inherit_' + name, lambda name=name: check(set_handle_information(self.handles[name], 1, 1)), open_only=True)
            def make_job():
                self.handles['job'].value = create_job(None, None)
                check(self.handles['job'])
            call('create_job', make_job, open_only=True)
            def contain():
                limits = ExtendedLimit(); limits.basic.flags = 0x2000
                check(set_job(self.handles['job'], 9, c.byref(limits), c.sizeof(limits)))
                actual = ExtendedLimit()
                check(query_job(self.handles['job'], 9, c.byref(actual), c.sizeof(actual), None))
                if not actual.basic.flags & 0x2000 or actual.basic.flags & 0x1800:
                    raise PermissionError('Job containment unavailable')
            call('contain_job', contain, open_only=True)
            size = SIZE()
            call('attribute_size', lambda: init_attrs(None, 2, 0, c.byref(size)), open_only=True)
            if not 0 < size.value <= 65536: raise ValueError('Invalid native attribute size')
            self.attrs = c.create_string_buffer(size.value)
            def attributes():
                check(init_attrs(self.attrs, 2, 0, c.byref(size))); self.attrs_initialized = True
                if self.pipe_exec:
                    self.child_handles = (H * 2)(self.handles['child_input'].value, self.handles['child_output'].value)
                    check(update_attr(self.attrs, 0, 0x20002, self.child_handles, c.sizeof(self.child_handles), None, None))
                else:
                    check(update_attr(self.attrs, 0, 0x20016, self.pty, c.sizeof(H), None, None))
                self.jobs = (H * 1)(self.handles['job'].value)
                check(update_attr(self.attrs, 0, 0x2000d, self.jobs, c.sizeof(self.jobs), None, None))
            call('attributes', attributes, open_only=True)
            startup = StartupEx(); startup.startup.cb = c.sizeof(startup)
            startup.startup.flags = 0x100
            if self.pipe_exec:
                startup.startup.stdin = self.handles['child_input']
                startup.startup.stdout = startup.startup.stderr = self.handles['child_output']
            startup.attributes = c.cast(self.attrs, c.c_void_p)
            executable = os.path.join(os.environ['SystemRoot'], 'System32', 'cmd.exe')
            args = '"' + executable + '" /d /q' + ((' /s /c "' + command + '"') if command is not None else '')
            def spawn():
                ok = create_process(executable, c.create_unicode_buffer(args), None, None, self.pipe_exec,
                    0x80004 | (0x08000000 if self.pipe_exec else 0), None, str(cwd), c.byref(startup), c.byref(self.created_info))
                self.pid = self.created_info.pid
                check(ok)
            call('create_process', spawn, open_only=True)
            def verify():
                process = self._handle('process')
                if token_identity(process) != identity: raise PermissionError('Shell token mismatch')
                image = c.create_unicode_buffer(32768); length = w.DWORD(len(image))
                check(query_image(process, 0, image, c.byref(length)))
                if os.path.normcase(image.value) != os.path.normcase(executable): raise PermissionError('Shell image mismatch')
                creation, end, kernel, user = w.FILETIME(), w.FILETIME(), w.FILETIME(), w.FILETIME()
                check(process_times(process, c.byref(creation), c.byref(end), c.byref(kernel), c.byref(user)))
                self.identity = (self.pid, (creation.dwHighDateTime << 32) | creation.dwLowDateTime, image.value, identity)
            call('verify_process', verify, open_only=True)
            def resume_once():
                if resume(self._handle('thread')) == 0xffffffff: raise c.WinError(c.get_last_error())
            call('resume', resume_once, open_only=True)
        finally:
            # Cleanup belongs to this retained creation call, not a constructor.
            try:
                if self.attrs_initialized:
                    call('delete_attributes', lambda: delete_attrs(self.attrs))
                    self.attrs_initialized = False
            finally:
                failures = []
                for name in ('thread', 'child_input', 'child_output'):
                    try: call('creation_close_' + name, lambda name=name: self._close(name))
                    except BaseException as exc: failures.append(exc)
                if failures: raise failures[0]

    def output_available(self): return bool(self.handles['output'])

    def read(self, maximum):
        buf = c.create_string_buffer(maximum); size = w.DWORD()
        if not read_file(self.handles['output'], buf, len(buf), c.byref(size), None):
            error = c.get_last_error()
            if error in (109, 232): return b''
            raise c.WinError(error) # ERROR_INVALID_HANDLE is never peer EOF.
        if not size.value: raise OSError('Zero-byte read is not peer closure evidence')
        return buf.raw[:size.value]

    def write(self, data):
        while data:
            size = w.DWORD()
            check(write_file(self.handles['input'], data, len(data), c.byref(size), None))
            if not size.value: raise OSError('Zero-length ConPTY write')
            data = data[size.value:]

    def close_input(self): self._close('input')

    def resize(self, width, height):
        if self.pipe_exec: return
        if resize_pty(self.pty, Coord(width, height)) < 0: raise OSError('ConPTY resize failed')

    def poll(self):
        process = self._handle('process')
        if not process: return ('not_created', None)
        result = wait(process, 0)
        if result == 0x102: return ('running', None)
        if result == 0xffffffff: raise c.WinError(c.get_last_error())
        if result != 0: raise OSError('Unexpected process wait result')
        code = w.DWORD(); check(exit_code(process, c.byref(code)))
        return ('exited', code.value)

    def observe(self):
        state, code = self.poll()
        active = JobAccounting()
        job = self.handles['job']
        if job: check(query_job(job, 1, c.byref(active), c.sizeof(active), None))
        return state in ('not_created', 'exited'), not job or active.active == 0, code

    def terminate(self):
        if not self.handles['job']:
            self.termination_call = 'not_created'
            return
        if self.termination_call != 'not_entered': raise OSError('Termination already entered')
        self.termination_call = 'pending'
        result = kill_job(self.handles['job'], 1)
        error = c.get_last_error() if not result else None
        self.termination_result, self.termination_error = bool(result), error
        self.termination_call = 'succeeded' if result else 'failed'
        if not result: raise c.WinError(error)

    def close_pty(self):
        if self.pty:
            if self.pty_close_entered: raise OSError('PTY close already entered')
            self.pty_close_entered = True
            close_pty(self.pty)
        self.pty_closed = True

    def release_handles(self):
        if not self.pty_closed: raise OSError('PTY close not retired')
        if self.attrs_initialized: raise OSError('Attribute deletion remains unknown')
        failures = []
        for name in self.handles:
            try: self._close(name)
            except BaseException as exc: failures.append(exc)
        if failures: raise failures[0]
