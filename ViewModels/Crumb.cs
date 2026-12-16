using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskAnalyzer.Models;

namespace DiskAnalyzer.ViewModels;

/// <summary>One segment in the folder-browser breadcrumb trail.</summary>
public sealed partial class Crumb : ObservableObject
{
    private readonly Action<FileSystemNode> _go;

    public FileSystemNode Node { get; }
    public string Label { get; }
    public bool IsLast { get; }

    public Crumb(FileSystemNode node, string label, bool isLast, Action<FileSystemNode> go)
    {
        Node = node;
        Label = label;
        IsLast = isLast;
        _go = go;
    }

    [RelayCommand]
    private void Go() => _go(Node);
}