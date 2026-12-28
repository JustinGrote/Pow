local dap

local function run()
  vim.opt.runtimepath:prepend(vim.fn.getcwd() .. '/editors/neovim')
  vim.opt.runtimepath:prepend(assert(vim.env.NVIM_DAP_PATH, 'Set NVIM_DAP_PATH to the nvim-dap checkout'))
  dap = require('dap')
  require('powershell_lsp').setup_dap()
  assert(not dap.session(), 'Setting up nvim-dap must not start a debug session')

  local file = vim.fn.getcwd() .. '/editors/vscode/test/fixtures/debug.ps1'
  vim.cmd.edit(vim.fn.fnameescape(file))
  vim.api.nvim_win_set_cursor(0, { 2, 0 })
  dap.set_breakpoint()
  local stopped
  dap.listeners.after.event_stopped['powershell-lsp-test'] = function(session, event)
    if event.reason == 'breakpoint' then
      stopped = session
    end
  end
  dap.run({ type = 'powershell-lsp', request = 'launch', name = 'Test PowerShell', script = file })
  assert(vim.wait(10000, function() return stopped ~= nil end), 'The PowerShell debugger did not hit the breakpoint')

  local frame
  stopped:request('stackTrace', { threadId = 1 }, function(err, response)
    assert(not err, vim.inspect(err))
    frame = response.stackFrames[1]
  end)
  assert(vim.wait(10000, function() return frame ~= nil end), 'The PowerShell debugger returned no frame')
  assert(frame.line == 2, vim.inspect(frame))

  dap.continue()
  assert(vim.wait(10000, function() return not dap.session() end), 'The PowerShell session did not terminate')
end

local ok, failure = xpcall(run, debug.traceback)
if not ok then
  if dap then dap.close() end
  io.stderr:write(failure .. '\n')
  vim.cmd('cquit')
end
vim.cmd('qa!')
