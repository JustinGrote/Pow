local M = {}

function M.setup_dap()
  local dap = require('dap')
  if dap.adapters['powershell-lsp'] then
    return
  end
  dap.adapters['powershell-lsp'] = {
    type = 'executable',
    command = vim.env.POWERSHELL_LSP_SERVER or 'powershell-lsp',
    args = { 'dap' },
  }
  dap.configurations.ps1 = dap.configurations.ps1 or {}
  table.insert(dap.configurations.ps1, {
    type = 'powershell-lsp',
    request = 'launch',
    name = 'Debug PowerShell script',
    script = '${file}',
  })
end

return M
