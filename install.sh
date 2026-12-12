#!/bin/bash

# TuringMonitor Installation Script
# This script builds and installs TuringMonitor as a systemd service.

set -e

APP_NAME="TuringMonitor"
INSTALL_DIR="/usr/local/bin/$APP_NAME"
CONFIG_DIR="/etc/$APP_NAME"
SERVICE_FILE="/etc/systemd/system/turing-monitor.service"

echo "🚀 Starting installation of $APP_NAME..."

# Check for dotnet 10
if ! dotnet --version | grep -q "^10\."; then
    echo "❌ Error: .NET 10 SDK is required but not found."
    exit 1
fi

# Build the project (Native AOT)
echo "📦 Building $APP_NAME (Native AOT)..."
PUBLISH_DIR="bin/Release/net10.0/linux-x64/publish"
dotnet publish -c Release -r linux-x64 --self-contained true

# Verify build output exists
if [ ! -f "$PUBLISH_DIR/TuringMonitor" ]; then
    echo "❌ Error: Build output not found at $PUBLISH_DIR/TuringMonitor"
    exit 1
fi

echo "✅ Build successful."

# Create directories
echo "📂 Creating installation directories..."
sudo mkdir -p "$INSTALL_DIR"
sudo mkdir -p "$CONFIG_DIR"
sudo mkdir -p /var/lib/turing-monitor
sudo chmod 755 /var/lib/turing-monitor

# Game telemetry: shared CSV log folder (sticky so any user can write sessions,
# e.g. games launched from Steam by any desktop user)
sudo mkdir -p /var/lib/turing-monitor/game
sudo chmod 1777 /var/lib/turing-monitor/game

# MangoHud profile for game telemetry — installed once, never overwritten
# (users may have customized it). TWO copies:
#   /etc/...            — non-sandboxed launches (native games, Lutris)
#   $HOME/.config/...   — Steam games: the pressure-vessel sandbox hides host
#                         /etc and /var from the game; $HOME is the only shared
#                         path, so the config and the CSV folder MUST live there.
TARGET_USER="${SUDO_USER:-$USER}"
USER_CONF_DIR="$(getent passwd "$TARGET_USER" | cut -d: -f6)/.config/MangoHud"
USER_GAME_DIR="$(getent passwd "$TARGET_USER" | cut -d: -f6)/.local/share/TuringMonitor/game"
sudo -u "$TARGET_USER" mkdir -p "$USER_CONF_DIR" "$USER_GAME_DIR"

if [ ! -f "$CONFIG_DIR/turingmonitor.conf" ]; then
    echo "📝 Installing MangoHud game telemetry profile to $CONFIG_DIR/turingmonitor.conf"
    sudo cp Assets/MangoHud/turingmonitor.conf "$CONFIG_DIR/turingmonitor.conf"
    sudo chmod 644 "$CONFIG_DIR/turingmonitor.conf"
else
    echo "ℹ️  MangoHud profile already exists at $CONFIG_DIR/turingmonitor.conf (kept)"
fi

if [ ! -f "$USER_CONF_DIR/turingmonitor.conf" ]; then
    echo "📝 Installing MangoHud game telemetry profile to $USER_CONF_DIR/turingmonitor.conf"
    sudo -u "$TARGET_USER" cp Assets/MangoHud/turingmonitor.conf "$USER_CONF_DIR/turingmonitor.conf"
    echo "🚀 Steam launch option: MANGOHUD_CONFIGFILE=\$HOME/.config/MangoHud/turingmonitor.conf mangohud %command%"
else
    echo "ℹ️  MangoHud profile already exists at $USER_CONF_DIR/turingmonitor.conf (kept)"
fi

# Stop service if exists and is running
if systemctl is-active --quiet turing-monitor.service; then
    echo "🛑 Stopping existing service for update..."
    sudo systemctl stop turing-monitor.service
fi

# Preserve runtime state/custom configs from previous installation
TMP_BACKUP="$(mktemp -d)"
trap 'sudo rm -rf "$TMP_BACKUP"' EXIT
if [ -d "$INSTALL_DIR/Assets/Themes/Default/IconCache" ]; then
    sudo cp -a "$INSTALL_DIR/Assets/Themes/Default/IconCache" "$TMP_BACKUP/IconCache"
fi
if [ ! -f "Assets/Themes/Default/theme.json" ] && [ -f "$INSTALL_DIR/Assets/Themes/Default/theme.json" ]; then
    sudo cp -a "$INSTALL_DIR/Assets/Themes/Default/theme.json" "$TMP_BACKUP/theme.json"
fi
if [ ! -f "appsettings.local.json" ] && [ -f "$INSTALL_DIR/appsettings.local.json" ]; then
    sudo cp -a "$INSTALL_DIR/appsettings.local.json" "$TMP_BACKUP/appsettings.local.json"
fi

# Clean install dir for idempotency (safe guard against empty/wrong dir)
if [ -d "$INSTALL_DIR" ] && [ -n "$(ls -A "$INSTALL_DIR" 2>/dev/null)" ]; then
    echo "🧹 Cleaning previous installation in $INSTALL_DIR..."
    sudo rm -rf "$INSTALL_DIR"/*
fi

# Copy binary and assets (publish output already includes Assets and appsettings.json)
echo "📝 Copying binary and assets..."
sudo cp -r "$PUBLISH_DIR"/* "$INSTALL_DIR/"
if [ -f "appsettings.local.json" ]; then
    sudo cp appsettings.local.json "$INSTALL_DIR/"
    sudo chmod 600 "$INSTALL_DIR/appsettings.local.json"
elif [ -f "$TMP_BACKUP/appsettings.local.json" ]; then
    sudo cp -a "$TMP_BACKUP/appsettings.local.json" "$INSTALL_DIR/appsettings.local.json"
    sudo chmod 600 "$INSTALL_DIR/appsettings.local.json"
fi
if [ -f "$TMP_BACKUP/theme.json" ]; then
    sudo cp -a "$TMP_BACKUP/theme.json" "$INSTALL_DIR/Assets/Themes/Default/theme.json"
fi
if [ -d "$TMP_BACKUP/IconCache" ]; then
    sudo cp -a "$TMP_BACKUP/IconCache" "$INSTALL_DIR/Assets/Themes/Default/IconCache"
fi

# Create systemd service
echo "⚙️ Creating systemd service..."
sudo tee "$SERVICE_FILE" > /dev/null <<EOF
[Unit]
Description=Turing Smart Screen Monitor Service
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
WorkingDirectory=$INSTALL_DIR
ExecStart=$INSTALL_DIR/TuringMonitor
Restart=always
RestartSec=5
# Ensure the service can access the serial port
Group=dialout
NoNewPrivileges=true
ProtectSystem=full
ReadWritePaths=$INSTALL_DIR

[Install]
WantedBy=multi-user.target
EOF

# Fix permissions
echo "🛡️ Setting up permissions..."
sudo usermod -a -G dialout "${SUDO_USER:-$USER}"
sudo chmod +x "$INSTALL_DIR/TuringMonitor"

# Reload, enable and restart service
echo "🔄 Reloading and restarting service..."
sudo systemctl daemon-reload
sudo systemctl enable turing-monitor.service
sudo systemctl restart turing-monitor.service

echo "✅ Installation and update complete!"
echo "💡 You can start the service with: sudo systemctl start turing-monitor"
echo "💡 To view logs: journalctl -u turing-monitor -f"
echo "⚠️ Note: You might need to logout and login again for the 'dialout' group changes to take effect."