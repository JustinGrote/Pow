local terminal = require('powershell_lsp.terminal')

describe('PowerShell shared terminal opt-in', function()
  local previous_vim, client, decision, prompted
  local root = '/local/workspace'
  local state = '/local/state/nvim'
  local file = root .. '/script.ps1'
  local server = '/local/bin/pow'
  local pwsh = '/local/bin/pwsh'
  local real_file

  before_each(function()
    previous_vim = _G.vim
    real_file, decision, prompted = file, nil, nil
    client = {
      initialized = true,
      root_dir = root,
      workspace_folders = { { uri = 'file://' .. root } },
      config = { cmd = { 'pow' } },
      is_stopped = function() return false end,
    }
    _G.vim = {
      api = { nvim_get_current_buf = function() return 1 end, nvim_buf_get_name = function() return file end },
      bo = { { buftype = '', filetype = 'ps1' } },
      env = {},
      fn = {
        has = function() return 1 end,
        exepath = function(cmd) return cmd == 'pow' and server or pwsh end,
        stdpath = function() return state end,
        jobstart = function() error('must not start a child') end,
      },
      fs = {
        normalize = function(path) return path end,
        relpath = function(base, path) return path:match('^' .. base .. '/(.*)$') end,
        dirname = function(path) return path:match('^(.+)/[^/]+$') end,
        joinpath = function(...) return table.concat({ ... }, '/') end,
      },
      uv = {
        fs_realpath = function(path) return path == file and real_file or path end,
        fs_stat = function(path)
          return { type = (path == root or path == state) and 'directory' or 'file' }
        end,
      },
      lsp = { get_clients = function() return { client } end },
      uri_to_fname = function(uri) return uri:sub(#'file://' + 1) end,
      secure = { read = function(path) prompted = path; return decision end },
    }
  end)

  after_each(function() _G.vim = previous_vim end)

  it('does not request trust without a real workspace', function()
    client.root_dir = nil
    assert.has_error(terminal.open, 'This script must belong to a local PowerShell LSP workspace with one root')
    assert.is_nil(prompted)
  end)

  it('does not request trust for a symlink outside the workspace or a custom LSP transport', function()
    real_file = '/local/elsewhere/script.ps1'
    assert.has_error(terminal.open, 'This script must belong to a local PowerShell LSP workspace with one root')
    real_file = file
    client.config.cmd = function() end
    assert.has_error(terminal.open, 'The shared terminal requires the local pow executable')
    assert.is_nil(prompted)
  end)

  it('accepts only Neovim directory trust and does not prompt from attach', function()
    decision = 'trusted file content'
    assert.has_error(terminal.attach, 'Run :PowerShellLspTerminal before attaching')
    assert.is_nil(prompted)
    assert.has_error(terminal.open, 'Trust this PowerShell LSP workspace before opening a shared terminal')
    assert.equals(root, prompted)
  end)

  it('opts into timeout notifications and shows the warning', function()
    local message, level
    vim.log = { levels = { WARN = 2 } }
    vim.notify = function(text, severity) message, level = text, severity end
    local config = dofile('editors/neovim/lsp/powershell_lsp.lua')
    assert.is_true(config.init_options.runspaceTimeoutNotification)
    config.handlers['powershell/runspaceTimeout'](nil, { message = 'Check whether your terminal is busy.' })
    assert.equals('Check whether your terminal is busy.', message)
    assert.equals(vim.log.levels.WARN, level)
  end)
end)
