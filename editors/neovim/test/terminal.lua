local function wait_for(description, fn)
  assert(vim.wait(15000, fn, 25), description)
end

local function quote(text)
  return "'" .. text:gsub("'", "''") .. "'"
end

local function run()
  local scratch = assert(vim.env.POW_NVIM_TEST_ROOT, 'Run this test through terminal.sh')
  assert(vim.fn.stdpath('state') == scratch .. '/state/nvim', 'Refusing to use non-test Neovim state')
  local repo = vim.fn.getcwd()
  vim.opt.runtimepath:prepend(repo .. '/editors/neovim')
  vim.cmd('filetype plugin on')

  local root = scratch .. '/local workspace'
  vim.fn.mkdir(root .. '/.git', 'p')
  local probe = root .. '/probe.ps1'
  local script = root .. '/run [script].ps1'
  local finished = root .. '/finished'
  local usable = root .. '/usable'
  vim.fn.writefile({ 'function Get-NvimTerminalStatic {}', 'Get-NvimTerminal' }, probe)
  vim.fn.writefile({ '$word = $global:NvimSharedWord', '$copy = $word',
    '[IO.File]::WriteAllText(' .. quote(finished) .. ', $copy)' }, script)

  vim.cmd.edit(vim.fn.fnameescape(probe))
  local probe_buf, probe_win = vim.api.nvim_get_current_buf(), vim.api.nvim_get_current_win()
  local client
  wait_for('PowerShell LSP did not start', function()
    client = vim.lsp.get_clients({ bufnr = probe_buf, name = 'powershell_lsp' })[1]
    return client and client.initialized
  end)
  assert(client.root_dir == root, vim.inspect(client.root_dir))
  local function completion()
    local response = assert(client:request_sync('textDocument/completion', {
      textDocument = vim.lsp.util.make_text_document_params(probe_buf),
      position = { line = 1, character = #'Get-NvimTerminal' },
    }, 5000, probe_buf))
    assert(not response.err, vim.inspect(response.err))
    return response.result
  end
  local function only_static()
    local items = completion()
    assert(#items == 1 and items[1].label == 'Get-NvimTerminalStatic', vim.inspect(items))
  end
  local function no_terminal()
    return not vim.iter(vim.api.nvim_list_bufs()):any(function(buf) return vim.bo[buf].buftype == 'terminal' end)
  end
  only_static()
  assert(vim.fn.filereadable(vim.fn.stdpath('state') .. '/trust') == 0, 'Opening a script changed trust')
  assert(no_terminal(), 'Opening a script must not start a terminal')
  assert(vim.secure.trust({ action = 'deny', path = root }))
  assert(not pcall(vim.cmd.PowerShellLspTerminal), 'A denied workspace opened a terminal')
  assert(vim.secure.trust({ action = 'allow', path = root }))
  assert(no_terminal(), 'Trust alone must not start a terminal')
  vim.cmd.PowerShellLspTerminal()
  local term = vim.api.nvim_get_current_buf()
  assert(vim.bo[term].buftype == 'terminal')
  local job = vim.bo[term].channel
  assert(job > 0 and not vim.env.POW_SESSION_SECRET)
  local function send(command)
    vim.api.nvim_chan_send(job, command .. '\r')
  end
  vim.api.nvim_set_current_win(probe_win)
  vim.cmd.PowerShellLspTerminal()
  assert(vim.api.nvim_get_current_buf() == term and vim.bo[term].channel == job, 'Opt-in spawned a second terminal')

  local prompt = 'PS ' .. root .. '>'
  wait_for('PowerShell terminal did not show a prompt', function()
    return table.concat(vim.api.nvim_buf_get_lines(term, 0, -1, false)):find(prompt, 1, true)
  end)
  local ready = root .. '/ready'
  send("function global:Get-NvimTerminalLive {}; $global:NvimSharedWord = 'from terminal'; " ..
    '[IO.File]::WriteAllText(' .. quote(ready) .. ', $PWD.Path)')
  if not vim.wait(15000, function() return vim.fn.filereadable(ready) == 1 end) then
    error('PowerShell terminal did not become ready: ' ..
      vim.inspect(vim.api.nvim_buf_get_lines(term, 0, -1, false)))
  end
  assert(vim.fn.readfile(ready)[1] == root, 'The terminal did not start in the workspace')
  wait_for('Terminal function did not appear in LSP completion', function()
    local result = completion()
    return vim.iter(result.items or result):any(function(item)
      return item.label == 'Get-NvimTerminalLive' and item.detail == 'PowerShell session'
    end)
  end)

  assert(vim.secure.trust({ action = 'remove', path = root }))
  wait_for('Removing directory trust did not close the shared terminal', function()
    return not vim.api.nvim_buf_is_valid(term)
  end)
  only_static()
  assert(vim.secure.trust({ action = 'allow', path = root }))
  vim.cmd.PowerShellLspTerminal()
  local second = vim.api.nvim_get_current_buf()
  vim.api.nvim_set_current_win(probe_win)
  vim.lsp.buf_detach_client(probe_buf, client.id)
  wait_for('LSP detach did not close the shared terminal', function()
    return not vim.api.nvim_buf_is_valid(second)
  end)
  only_static()

  vim.api.nvim_win_set_buf(probe_win, probe_buf)
  vim.cmd.PowerShellLspTerminal()
  local third = vim.api.nvim_get_current_buf()
  wait_for('Reopened PowerShell terminal did not show a prompt', function()
    return table.concat(vim.api.nvim_buf_get_lines(third, 0, -1, false)):find(prompt, 1, true)
  end)
  vim.api.nvim_chan_send(vim.bo[third].channel, 'exit\r')
  wait_for('Exiting PowerShell did not close the shared terminal', function()
    return not vim.api.nvim_buf_is_valid(third)
  end)
  only_static()
end

local ok, failure = xpcall(run, debug.traceback)
if not ok then
  io.stderr:write(failure .. '\n')
  vim.cmd('cquit')
end
vim.cmd('qa!')
