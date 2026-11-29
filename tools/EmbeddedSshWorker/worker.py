"""Private Host-owned SSH worker. All grants arrive over inherited parent pipes.

No ambient authorized_keys, passwords, agent, forwarding, or installation.
Run with -I -B; load only the adjacent hash-pinned AsyncSSH wheel.
"""
import asyncio
import dataclasses
import hashlib
import ipaddress
import json
import os
import pathlib
import re
import secrets
import sys
import time
import uuid

HERE = pathlib.Path(__file__).absolute().parent
WHEEL = HERE / 'asyncssh-2.24.1-py3-none-any.whl'
if hashlib.sha256(WHEEL.read_bytes()).hexdigest() != 'fc560b4f43be0f0c602d184783e5e3876f5d24d933a25359d86e5a50a5f46fe5':
    raise RuntimeError('SSH provider pin mismatch')
sys.path.insert(0, str(WHEEL))
sys.path.insert(0, str(HERE))
import asyncssh
from asyncssh import misc as ssh_misc
from windows_native import ordinary_sid, NativePty, PathCustody, Registry, Reservations

@dataclasses.dataclass(frozen=True)
class Grant:
    agent: str
    account: str
    host: str
    sid: str
    public_key: str
    operations: tuple
    root: str
    expires: float
    generation: str

@dataclasses.dataclass(frozen=True)
class Ticket:
    grant: Grant
    key: object
    operations: frozenset
    deadline: float


def require_sftp_open_backend():
    # Exact hash-pinned AsyncSSH 2.24.1 has a no-op make_sparse_file only
    # when this marker is False. Its optional pywin32 branch can fail after
    # acquisition but before returning the file to our retained ownership.
    # Refuse that unqualified runtime combination; do not mutate the library.
    if getattr(ssh_misc, '_pywin32_available', None) is not False:
        raise RuntimeError('Unsupported SFTP acquisition backend')

def plain_root(root):
    p = pathlib.Path(root)
    if not p.is_absolute() or not p.is_dir(): raise ValueError('Absolute existing root required')
    for part in (p, *p.parents):
        if part.lstat().st_file_attributes & 0x400: raise PermissionError('Reparse root')
    return p

class Owner:
    def __init__(self, host, sid, grants, host_key):
        require_sftp_open_backend()
        if ordinary_sid() != sid: raise PermissionError('Worker SID mismatch')
        self.host, self.sid, self.host_key = host, sid, host_key
        self.grants = {}; self.tickets = {}; self.connections = set(); self.revoked = set()
        self.listener = None; self.closed = False
        self.shell_tasks = set()
        self.native_ptys = Registry()
        self.protocol_slots = Reservations(1024)
        self.file_records = set()
        self.cleanup_errors = []
        if len(grants) > 128: raise ValueError('Too many grants')
        for g in grants:
            uuid.UUID(g.agent)
            if g.host != host or g.sid != sid or not g.account or not g.generation:
                raise PermissionError('Grant binding mismatch')
            if not set(g.operations) <= {'shell', 'sftp'} or not g.operations:
                raise ValueError('Invalid grant scope')
            plain_root(g.root)
            key = asyncssh.import_public_key(g.public_key)
            if g.agent in self.grants: raise ValueError('Duplicate agent enrollment')
            self.grants[g.agent] = (g, key)

    def current(self, grant):
        return (not self.closed and grant.agent not in self.revoked and
                time.time() < grant.expires and self.grants.get(grant.agent, (None,))[0] == grant)

    def issue(self, agent, account, operations, lifetime=300):
        pair = self.grants.get(agent)
        if not pair or pair[0].account != account or not self.current(pair[0]):
            raise PermissionError('No matching enrolled grant')
        requested = frozenset(operations)
        if not requested or not requested <= set(pair[0].operations): raise PermissionError('Scope denied')
        if not 0 < lifetime <= 900: raise ValueError('Invalid lifetime')
        self.tickets = {k: v for k, v in self.tickets.items() if v[0].deadline > time.monotonic()}
        if len(self.tickets) + len(self.connections) >= 128: raise RuntimeError('SSH capacity reached')
        # Opaque lookup ID is not a bearer credential: its one exact enrolled key
        # must still sign the SSH session. Do not persist or log the identifier.
        lookup = secrets.token_hex(32)
        self.tickets[lookup] = (Ticket(pair[0], pair[1], requested, time.monotonic() + 30), lifetime)
        return lookup

    def revoke(self, agent):
        self.revoked.add(agent)
        self.tickets = {k: v for k, v in self.tickets.items() if v[0].grant.agent != agent}
        for server in tuple(self.connections):
            if server.ticket and server.ticket.grant.agent == agent: server.close()

    def cancel(self, lookup):
        self.tickets.pop(lookup, None)
        for server in tuple(self.connections):
            if server.lookup == lookup: server.close()

    async def start(self, address, port):
        ip = ipaddress.ip_address(address)
        if ip.is_unspecified or not 49152 <= port <= 65535: raise ValueError('Explicit address and high port required')
        self.listener = await asyncssh.create_server(lambda: Server(self), address, port,
            server_host_keys=[self.host_key], authorized_client_keys=None,
            public_key_auth=True, password_auth=False, kbdint_auth=False,
            host_based_auth=False, gss_auth=False, gss_kex=False,
            process_factory=shell, sftp_factory=Files, sftp_version=3,
            allow_scp=False, encoding=None, login_timeout=10,
            max_pktsize=32768, window=262144)
        return self.listener

    async def close(self):
        self.closed = True; self.tickets.clear()
        if self.listener: self.listener.close()
        sessions = tuple(self.connections)
        for server in sessions: server.close()
        await asyncio.gather(*(s.connection.wait_closed() for s in sessions), return_exceptions=True)
        await asyncio.gather(*tuple(self.shell_tasks), return_exceptions=True)
        if self.listener: await self.listener.wait_closed()
        if self.cleanup_errors: raise RuntimeError('SSH cleanup reported native termination failures')
        self.native_ptys.reap()
        if self.native_ptys.entries or self.file_records or self.protocol_slots.used:
            raise RuntimeError('SSH custody remains pending or unknown')

class Server(asyncssh.SSHServer):
    def __init__(self, owner):
        self.owner = owner; self.ticket = None; self.lookup = None
        self.admitted = False; self.deadline = 0; self.timer = None
        self.ptys = set(); self.tasks = set(); self.channel_slots = Reservations(8)

    def connection_made(self, connection):
        self.connection = connection
        if len(self.owner.connections) >= 128: connection.abort(); return
        self.owner.connections.add(self)

    def begin_auth(self, username):
        # Freeze once. Changing username cannot replace an earlier key/grant.
        if self.lookup is None and re.fullmatch('[0-9a-f]{64}', username):
            self.lookup = username
            value = self.owner.tickets.get(username)
            self.ticket = value[0] if value else None
        return True

    def public_key_auth_supported(self): return True

    def validate_public_key(self, username, key):
        return bool(self.ticket and username == self.lookup and
                    self.owner.current(self.ticket.grant) and self.ticket.deadline > time.monotonic() and
                    key == self.ticket.key)

    def auth_completed(self):
        # Synchronous: no yield between signature success, atomic consume, and
        # gate enablement. No callback-probed key is stored or trusted here.
        value = self.owner.tickets.pop(self.lookup, None)
        if (not self.ticket or not value or value[0] is not self.ticket or
                not self.owner.current(self.ticket.grant) or self.ticket.deadline <= time.monotonic()):
            self.close(); return
        self.admitted = True
        self.deadline = time.monotonic() + min(value[1], self.ticket.grant.expires - time.time())
        self.timer = asyncio.get_running_loop().call_later(max(0, self.deadline - time.monotonic()), self.close)

    def require(self, operation):
        if (not self.admitted or not self.ticket or operation not in self.ticket.operations or
                not self.owner.current(self.ticket.grant) or time.monotonic() >= self.deadline):
            raise asyncssh.SFTPPermissionDenied('SSH grant unavailable')

    def channel(self, operation):
        self.require(operation)
        for pty in tuple(self.ptys):
            if pty.reapable(): self.ptys.discard(pty)
        self.owner.native_ptys.reap()
        local = self.channel_slots.acquire()
        try: global_slot = self.owner.protocol_slots.acquire()
        except BaseException: local.release(); raise
        return local, global_slot

    def close(self):
        self.admitted = False
        if self.timer: self.timer.cancel(); self.timer = None
        try:
            for pty in tuple(self.ptys):
                pty.begin_retirement('revoke')
        finally: self.connection.abort()

    def connection_lost(self, exc):
        self.close()
        self.owner.connections.discard(self)

async def shell(process):
    server = process.get_extra_info('connection').get_owner()
    # AsyncSSH cancellation is an observer cancellation, not native retirement.
    driver = asyncio.create_task(shell_driver(process, server))
    server.owner.shell_tasks.add(driver)
    def finished(task):
        server.owner.shell_tasks.discard(task)
        if not task.cancelled() and task.exception():
            server.owner.cleanup_errors.append('SHELL_DRIVER')
    driver.add_done_callback(finished)
    try: await asyncio.shield(driver)
    except asyncio.CancelledError:
        process.channel.abort()
        raise


def ssh_exit_status(native_code):
    """Pinned AsyncSSH public exit API is 8-bit. Never map a failure to zero.

    The exact DWORD remains in the retained native custody process observation.
    This mapping is protocol representation, not a new process observation.
    """
    if type(native_code) is not int or not 0 <= native_code <= 0xffffffff:
        raise ValueError('Invalid observed Windows exit status')
    return native_code if native_code <= 255 else 255


def native_shell_mode(command, terminal_type):
    """Select byte streams only for an exec request with no requested PTY.

    AsyncSSH's actual terminal type is None when no PTY was requested. An
    empty terminal type still requests PTY semantics. This selects I/O only;
    all receiver authorization, token and native custody checks remain intact.
    """
    return 'pipe-exec' if command is not None and terminal_type is None else 'pty'


async def shell_driver(process, server):
    pty = None; pumps = []; reservations = (); task = asyncio.current_task(); successful = False
    server.tasks.add(task)
    try:
        reservations = server.channel('shell')
        if process.subsystem: raise PermissionError('Unsupported subsystem')
        width, height = process.term_size[:2] if process.term_type else (80, 24)
        width, height = width or 80, height or 24
        if not (1 <= width <= 500 and 1 <= height <= 300): raise ValueError('Invalid PTY size')
        command = process.command
        if command is not None and (len(command) > 8192 or '\0' in command): raise ValueError('Invalid exec request')
        server.require('shell')
        server.owner.native_ptys.reap()
        pty = server.owner.native_ptys.allocate(str(uuid.uuid4()), NativePty(),
            (server.ticket.grant.root, width, height, command, native_shell_mode(command, process.term_type)))
        server.ptys.add(pty)
        pty.start()
        observation = await pty.observe_creation()
        if not observation['ready'] or observation['errors']:
            raise RuntimeError('PTY creation pending or failed')
        async def output():
            while True:
                data = await pty.read_chunk()
                if not data: break
                server.require('shell')
                if process.is_closing(): raise EOFError('Channel closed')
                pty.forward_enter()
                try:
                    process.stdout.write(data)
                    await process.stdout.drain()
                finally: pty.forward_returned()
            # drain() is only AsyncSSH high/low-water flow control. A final
            # small write may still be queued behind a zero peer window.
            while True:
                server.require('shell')
                if process.is_closing(): raise EOFError('Channel closed')
                observation = pty.snapshot()
                if observation['discard'] or observation['errors']: raise RuntimeError('Output incomplete')
                queued = process.channel.get_write_buffer_size()
                if type(queued) is not int or queued < 0: raise RuntimeError('Invalid output buffer observation')
                if queued == 0: break
                await asyncio.sleep(.01)
            # No await from empty-buffer/authority check through completion.
            # Custody checks its absolute deadline again under its state lock.
            pty.output_delivered()
        async def input_():
            while True:
                try: data = await process.stdin.read(16384)
                except asyncssh.TerminalSizeChanged as e:
                    server.require('shell'); await pty.resize(e.width, e.height); continue
                if not data: pty.finish_input(); return
                server.require('shell'); await pty.write_chunk(data)
        pumps = [asyncio.create_task(output()), asyncio.create_task(input_())]
        while True:
            server.require('shell')
            if process.is_closing(): raise EOFError('Channel closed')
            for pump in pumps:
                if pump.done() and not pump.cancelled() and pump.exception(): raise pump.exception()
            observation = pty.snapshot()
            if observation['discard'] or observation['errors']: raise RuntimeError('PTY/output incomplete')
            if observation['native_retired'] and observation['delivered']:
                state, code = observation['process']
                if state != 'exited' or code is None: raise RuntimeError('Exit observation missing')
                server.require('shell')
                if process.channel.get_write_buffer_size() != 0: raise RuntimeError('Output buffer not empty')
                process.exit(ssh_exit_status(code))
                successful = True
                break
            await asyncio.sleep(.025)
    except (Exception, asyncio.CancelledError):
        if pty: pty.begin_retirement('io_failure')
        # A graceful close would wait for unsent payload and could outlive the
        # authorization/deadline. Abort this channel; do not report clean exit.
        process.channel.abort()
    finally:
        # No cancellation of a native-operation wrapper or forwarding pump.
        # Close wakes SSH stdin/drain; retain this driver until they actually end.
        if successful: process.close()
        else: process.channel.abort()
        await process.wait_closed()
        await asyncio.gather(*pumps, return_exceptions=True)
        if pty:
            pty.terminal()
            if pty.reapable():
                server.ptys.discard(pty)
                server.owner.native_ptys.reap()
        for reservation in reservations: reservation.release()
        server.tasks.discard(task)

class Files(asyncssh.SFTPServer):
    def __init__(self, channel):
        self.server = channel.get_connection().get_owner()
        self.reservations = self.server.channel('sftp')
        self.custody = None; self.creating = False; self.exit_started = False
        self.files = {}; self.close_attempts = set(); self.directories = []
        self.server.owner.file_records.add(self)
        try:
            self.root = plain_root(self.server.ticket.grant.root)
            self.custody = PathCustody()
            self.custody.hold(self.root)
            super().__init__(channel, chroot=os.fsencode(self.root))
        except BaseException:
            self._retire()
            raise

    def map_path(self, path):
        self.server.require('sftp')
        if self.exit_started: raise asyncssh.SFTPPermissionDenied('SFTP retired')
        text = path.decode('utf-8', 'strict').replace('\\', '/')
        parts = text.split('/')
        if (len(text) > 2048 or any(x in text for x in (':', '\0')) or '..' in parts or
                text.startswith('//') or any(p.endswith((' ', '.')) and p != '.' for p in parts)):
            raise asyncssh.SFTPPermissionDenied('Invalid scoped path')
        for part in parts:
            if re.fullmatch(r'(?i)(con|prn|aux|nul|com[0-9]|lpt[0-9])(\..*)?', part):
                raise asyncssh.SFTPPermissionDenied('Device path denied')
        result = self.root.joinpath(*(p for p in parts if p and p != '.'))
        try: self.custody.hold(result, allow_new_final=self.creating)
        except (PermissionError, OSError) as e: raise asyncssh.SFTPPermissionDenied('Path custody unavailable') from e
        for item in (result, *result.parents):
            if item.exists() or item.is_symlink():
                st = item.lstat()
                if st.st_file_attributes & 0x400 or (item.is_file() and st.st_nlink != 1):
                    raise asyncssh.SFTPPermissionDenied('Links are unavailable')
        return os.fsencode(result)

    def open(self, path, flags, attrs):
        self.server.require('sftp')
        require_sftp_open_backend()
        if self.exit_started or len(self.files) >= 128: raise asyncssh.SFTPPermissionDenied('SFTP handle capacity reached')
        if flags & (asyncssh.FXF_WRITE | asyncssh.FXF_APPEND | asyncssh.FXF_TRUNC | asyncssh.FXF_CREAT):
            # Preserve originals: every write must create a new exclusive file.
            if not flags & asyncssh.FXF_WRITE or not flags & asyncssh.FXF_CREAT or flags & asyncssh.FXF_APPEND:
                raise asyncssh.SFTPPermissionDenied('Uploads must create a new file')
            # OpenSSH put sends CREAT|TRUNC rather than EXCL. Enforce exclusivity
            # here before any OS open, never truncate or overwrite an original.
            flags = (flags | asyncssh.FXF_EXCL) & ~asyncssh.FXF_TRUNC
        self.creating = bool(flags & asyncssh.FXF_CREAT)
        try:
            handle = super().open(path, flags, attrs)
            self.files[id(handle)] = handle
            return handle
        finally: self.creating = False

    def close(self, handle):
        identity = id(handle)
        if identity not in self.files: return
        if identity in self.close_attempts: raise OSError('SFTP file close remains unknown')
        self.close_attempts.add(identity)
        super().close(handle)
        del self.files[identity]
        self.close_attempts.remove(identity)

    def mkdir(self, path, attrs):
        self.creating = True
        try: os.mkdir(self.map_path(path))
        finally: self.creating = False

    async def scandir(self, path):
        if self.exit_started or len(self.directories) >= 128:
            raise asyncssh.SFTPPermissionDenied('SFTP directory capacity reached')
        record = {'handle': None, 'close_entered': False, 'closed': False}
        self.directories.append(record) # Retain before OS iterator acquisition.
        try:
            record['handle'] = os.scandir(self.map_path(path))
            for entry in record['handle']:
                self.server.require('sftp')
                if self.exit_started: raise asyncssh.SFTPPermissionDenied('SFTP retired')
                yield asyncssh.SFTPName(os.fsencode(entry.name), attrs=asyncssh.SFTPAttrs.from_local(entry.stat(follow_symlinks=False)))
        finally:
            self._close_directory(record)

    def _close_directory(self, record):
        if record['closed']: return
        if record['close_entered']: raise OSError('SFTP directory close remains unknown')
        record['close_entered'] = True
        if record['handle'] is not None: record['handle'].close()
        record['closed'] = True
        self.directories.remove(record)

    def denied(self, *args, **kwargs):
        raise asyncssh.SFTPPermissionDenied('Operation outside scoped transfer policy')

    open56 = setstat = lsetstat = fsetstat = remove = rmdir = rename = posix_rename = denied
    readlink = symlink = link = lock = unlock = denied

    def _retire(self):
        if self.exit_started: return
        self.exit_started = True
        try:
            for record in tuple(self.directories): self._close_directory(record)
            for handle in tuple(self.files.values()): self.close(handle)
            if self.custody: self.custody.close()
        except BaseException:
            self.server.owner.cleanup_errors.append('SFTP_CUSTODY')
            return # Strong owner record and both reservations stay quarantined.
        for reservation in self.reservations: reservation.release()
        self.server.owner.file_records.discard(self)

    def exit(self):
        if self.exit_started: return
        self._retire()
        return super().exit()

# Synchronous filesystem calls serialize with revoke on the worker event loop.
# Handle operations need their own check because they don't call map_path.
def guarded(name):
    method = getattr(asyncssh.SFTPServer, name)
    def call(self, *args, **kwargs):
        self.server.require('sftp')
        if self.exit_started: raise asyncssh.SFTPPermissionDenied('SFTP retired')
        return method(self, *args, **kwargs)
    return call
for _name in ('read', 'write', 'fstat', 'fstatvfs', 'fsync'):
    setattr(Files, _name, guarded(_name))

async def main():
    # stdin/stdout are private inherited pipes, never sockets or named endpoints.
    # A lost parent pipe tears down listener, SSH connections and shell jobs.
    owner = None
    async def receive():
        line = await asyncio.to_thread(sys.stdin.buffer.readline, 65537)
        if not line or len(line) > 65536 or not line.endswith(b'\n'): raise EOFError('Parent pipe closed or invalid')
        return json.loads(line)
    def reply(value):
        sys.stdout.write(json.dumps(value, separators=(',', ':')) + '\n'); sys.stdout.flush()
    try:
        init = await receive()
        grants = [Grant(**g) for g in init['grants']]
        host_key = asyncssh.read_private_key(init['hostKeyPath'])
        owner = Owner(init['host'], init['sid'], grants, host_key)
        await owner.start(init['address'], init['port'])
        public_host_key = ' '.join(host_key.export_public_key().decode().strip().split()[:2])
        reply({'ok': True, 'sid': owner.sid, 'hostKey': public_host_key})
        while True:
            request = await receive()
            try:
                if request['op'] == 'issue':
                    value = {'ticket': owner.issue(request['agent'], request['account'], request['operations'], request.get('lifetime', 300))}
                elif request['op'] == 'revoke':
                    owner.revoke(request['agent']); value = {}
                elif request['op'] == 'cancel':
                    owner.cancel(request['ticket']); value = {}
                elif request['op'] == 'stop': break
                else: raise ValueError('Unknown worker operation')
                reply({'ok': True, **value})
            except (ValueError, PermissionError, RuntimeError): reply({'ok': False, 'error': 'SSH request denied'})
    except EOFError: pass
    finally:
        if owner: await owner.close()

if __name__ == '__main__':
    asyncio.run(main())
