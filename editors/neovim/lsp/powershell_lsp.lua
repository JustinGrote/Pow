return {
  cmd = { vim.env.POW_SERVER or 'pow' },
  filetypes = { 'ps1' },
  root_markers = { '.git' },
  init_options = { runspaceTimeoutNotification = true },
  handlers = {
    ['powershell/runspaceTimeout'] = function(_, result)
      vim.notify(result.message, vim.log.levels.WARN)
    end,
  },
}
