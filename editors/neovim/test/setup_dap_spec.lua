local plugin = require('powershell_lsp')

describe('PowerShell nvim-dap setup', function()
  local dap
  local previous_dap
  local previous_vim

  before_each(function()
    previous_dap, previous_vim = package.loaded.dap, _G.vim
    dap = { adapters = {}, configurations = {} }
    package.loaded.dap = dap
    _G.vim = { env = {} }
  end)

  after_each(function()
    package.loaded.dap, _G.vim = previous_dap, previous_vim
  end)

  it('adds one launch alongside user configurations and honors the server override', function()
    local existing = { type = 'other-adapter', name = 'Existing PowerShell launch' }
    dap.configurations.ps1 = { existing }
    vim.env.POWERSHELL_LSP_SERVER = '/local/server override/powershell-lsp'

    plugin.setup_dap()
    plugin.setup_dap()

    assert.equals(vim.env.POWERSHELL_LSP_SERVER, dap.adapters['powershell-lsp'].command)
    assert.same({ 'dap' }, dap.adapters['powershell-lsp'].args)
    assert.equals(2, #dap.configurations.ps1)
    assert.equals(existing, dap.configurations.ps1[1])
    assert.equals('powershell-lsp', dap.configurations.ps1[2].type)
  end)

  it('does not replace a user-supplied PowerShell adapter or add a launch to it', function()
    local custom = { type = 'server', port = 48100 }
    dap.adapters['powershell-lsp'] = custom

    plugin.setup_dap()

    assert.equals(custom, dap.adapters['powershell-lsp'])
    assert.is_nil(dap.configurations.ps1)
  end)
end)
