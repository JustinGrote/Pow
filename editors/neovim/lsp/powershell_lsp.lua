return {
  cmd = { vim.env.POWERSHELL_LSP_SERVER or 'powershell-lsp' },
  filetypes = { 'ps1' },
  root_markers = { '.git' },
}
