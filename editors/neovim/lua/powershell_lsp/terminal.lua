local M = {}
local sessions = {}
local completion_method = 'powershell/setCompletionSession'
local adapter_name = 'pow-terminal'

local function local_path(path)
  if type(path) ~= 'string' or path:find('%c')
      or not (path:match('^/[^/\\]') or path == '/' or path:match('^%a:[/\\]')) then
    return nil
  end
  local real = vim.uv.fs_realpath(path)
  return real and vim.fs.normalize(real, { expand_env = false })
end

local function executable(command)
  return local_path(vim.fn.exepath(command))
end

local function workspace()
  local buf = vim.api.nvim_get_current_buf()
  local file = local_path(vim.api.nvim_buf_get_name(buf))
  assert(vim.bo[buf].buftype == '' and vim.bo[buf].filetype == 'ps1' and file
    and (vim.uv.fs_stat(file) or {}).type == 'file', 'Open a saved local PowerShell script first')

  local clients = vim.lsp.get_clients({ bufnr = buf, name = 'powershell_lsp' })
  local client = clients[1]
  assert(#clients == 1 and client.initialized and not client:is_stopped(),
    'A single active PowerShell LSP client is required')
  local root = local_path(client.root_dir)
  local folders = client.workspace_folders or {}
  local folder = folders[1] and folders[1].uri
  assert(root and (vim.uv.fs_stat(root) or {}).type == 'directory' and vim.fs.relpath(root, file)
    and #folders == 1 and type(folder) == 'string' and folder:match('^file:///')
    and local_path(vim.uri_to_fname(folder)) == root,
    'This script must belong to a local PowerShell LSP workspace with one root')

  local server = executable(vim.env.POW_SERVER or 'pow')
  local cmd = client.config.cmd
  assert(server and type(cmd) == 'table' and #cmd == 1 and executable(cmd[1]) == server,
    'The shared terminal requires the local pow executable')
  return client, root, server, buf
end

local function trust_snapshot(path, root)
  -- Match Neovim 0.13's trust database without prompting on reuse or revocation.
  if (vim.uv.fs_lstat(path) or {}).type ~= 'file' then
    return nil
  end
  local file = io.open(path, 'r')
  if not file then
    return nil
  end
  local contents = file:read('*a')
  file:close()
  local entry
  for line in (contents or ''):gmatch('[^\n]+') do
    local decision, name = line:match('^(%S+) (.+)$')
    if name == root then
      entry = decision
    end
  end
  return entry == 'directory' and contents or nil
end

local function close(session, wiping)
  if sessions[session.client.id] ~= session then
    return
  end
  sessions[session.client.id] = nil
  session.watch:close()
  vim.api.nvim_del_augroup_by_id(session.group)
  if session.published and not session.client:is_stopped() then
    pcall(session.client.notify, session.client, completion_method, { isolated = false })
  end
  if session.job then
    pcall(vim.fn.jobstop, session.job)
  end
  if not wiping and vim.api.nvim_buf_is_valid(session.buf) then
    vim.api.nvim_buf_delete(session.buf, { force = true })
  end
end

local function active(client, root, server)
  local session = sessions[client.id]
  if session and (session.root ~= root or session.server ~= server
      or vim.fn.jobwait({ session.job }, 0)[1] ~= -1
      or trust_snapshot(session.trust_file, root) ~= session.trust) then
    close(session)
    error('The PowerShell shared terminal is no longer available; opt in again to reopen it')
  end
  return session
end

local function show(buf)
  local win = vim.fn.bufwinid(buf)
  if win ~= -1 then
    vim.api.nvim_set_current_win(win)
  else
    vim.cmd.sbuffer({ args = { tostring(buf) }, mods = { split = 'botright' } })
  end
end

local function hex(bytes)
  return (bytes:gsub('.', function(byte) return ('%02x'):format(byte:byte()) end))
end

function M.open()
  assert(vim.fn.has('nvim-0.13') == 1, 'The PowerShell shared terminal requires Neovim 0.13 or newer')
  local client, root, server, source = workspace()
  local current = active(client, root, server)
  if current then
    show(current.buf)
    return current.buf
  end

  local manifest = vim.fs.joinpath(vim.fs.dirname(server), 'module', 'Pow.psd1')
  assert((vim.uv.fs_stat(manifest) or {}).type == 'file', 'Cannot find the Pow module next to the server')
  local command = "$ErrorActionPreference = 'Stop'; Import-Module -Name '" ..
    manifest:gsub("'", "''") .. "'; Start-TerminalSession"
  -- Keep the invoked name for wrapper symlinks such as Snap's pwsh.
  local pwsh = vim.fn.exepath(vim.env.POW_PWSH or 'pwsh')
  assert(local_path(pwsh), 'Cannot find pwsh')
  local state_dir = local_path(vim.fn.stdpath('state'))
  assert(state_dir and not vim.fs.relpath(root, state_dir), 'Neovim trust state must be outside the workspace')
  assert(vim.secure.read(root) == true, 'Trust this PowerShell LSP workspace before opening a shared terminal')
  -- The trust prompt can run the event loop; do not start a job for a client that detached during it.
  assert(not client:is_stopped() and vim.lsp.buf_is_attached(source, client.id),
    'The PowerShell LSP client detached before the terminal could start')

  local bytes = assert(vim.uv.random(48), 'Could not generate PowerShell session credentials')
  local pipe = 'pow-' .. hex(bytes:sub(1, 16))
  local secret = hex(bytes:sub(17, 32))
  local debug_pipe = 'pow-d-' .. hex(bytes:sub(33, 48))
  local trust_file = vim.fs.joinpath(state_dir, 'trust')
  local watch = assert(vim.uv.new_fs_event(), 'Could not watch Neovim directory trust')
  local session
  local watching = watch:start(state_dir, {}, vim.schedule_wrap(function(err, name)
    if session and (err or not name or name == 'trust' or name == vim.fs.basename(state_dir)) then
      close(session)
    end
  end))
  local trust = watching and trust_snapshot(trust_file, root)
  if not trust then
    watch:close()
    error('Could not verify and watch Neovim directory trust')
  end

  local buf = vim.api.nvim_create_buf(false, true)
  local group = vim.api.nvim_create_augroup('PowerShellLspTerminal' .. client.id, { clear = true })
  session = { client = client, root = root, server = server, buf = buf, group = group, watch = watch,
    trust_file = trust_file, trust = trust, debug_pipe = debug_pipe }
  sessions[client.id] = session
  vim.api.nvim_create_autocmd('LspDetach', {
    group = group,
    buffer = source,
    callback = function(event)
      if event.data.client_id == client.id then
        close(session)
      end
    end,
  })
  vim.api.nvim_create_autocmd('BufWipeout', {
    group = group, buffer = buf, callback = function() close(session, true) end,
  })
  vim.api.nvim_create_autocmd('VimLeavePre', { group = group, callback = function() close(session) end })

  local ok, err = pcall(function()
    show(buf)
    assert(sessions[client.id] == session and trust_snapshot(trust_file, root) == trust,
      'Neovim directory trust changed before the terminal could start')
    local job = vim.fn.jobstart({
      pwsh, '-NoLogo', '-NoProfile', '-NoExit', '-CustomPipeName', debug_pipe, '-Command', command,
    }, {
      term = true,
      cwd = root,
      env = {
        POW_SESSION_PIPE = pipe,
        POW_SESSION_SECRET = secret,
        POW_EDITOR_PIPE = '',
        POW_EDITOR_TOKEN = '',
      },
      on_exit = function(_, code)
        if sessions[client.id] == session then
          close(session)
          if code ~= 0 then
            vim.notify('PowerShell shared terminal exited with code ' .. code, vim.log.levels.WARN)
          end
        end
      end,
    })
    assert(job > 0, 'Could not start the PowerShell shared terminal')
    session.job = job
    session.published = client:notify(completion_method,
      { pipeName = pipe, secret = secret, timeoutSeconds = vim.g.pow_shared_terminal_timeout })
    assert(session.published, 'Could not register the PowerShell completion session')
  end)
  if not ok then
    close(session)
    error(err)
  end
  return buf
end

local function attach_adapter(callback, config)
  local client, root, server = workspace()
  assert(config.clientId == client.id, 'Attach from the PowerShell workspace that owns this terminal')
  local session = assert(active(client, root, server), 'Run :PowerShellLspTerminal before attaching')
  local env = vim.fn.environ()
  env.POW_DAP_PIPE = session.debug_pipe
  local entries = {}
  for key, value in pairs(env) do
    entries[#entries + 1] = key .. '=' .. value
  end
  callback({ type = 'executable', command = server, args = { 'dap' }, options = { env = entries } })
end

function M.attach()
  local client, root, server = workspace()
  assert(active(client, root, server), 'Run :PowerShellLspTerminal before attaching')
  local ok, dap = pcall(require, 'dap')
  assert(ok, 'nvim-dap is required to attach to the PowerShell shared terminal')
  assert(not dap.adapters[adapter_name] or dap.adapters[adapter_name] == attach_adapter,
    'The shared terminal adapter name is already in use')
  dap.adapters[adapter_name] = attach_adapter
  dap.run({ type = adapter_name, request = 'attach', name = 'Attach to PowerShell terminal', clientId = client.id },
    { new = true })
end

return M
