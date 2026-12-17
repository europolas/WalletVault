using System.Windows;
using System.Windows.Controls;

namespace WalletVault;

public partial class MainWindow
{
    private StackPanel PreviousLocalCopies()
    {
        var list=new StackPanel();
        async Task ReadCopies()
        {
            list.Children.Clear();
            list.Children.Add(T("Reading previous local copies…","Caption"));
            try
            {
                string root=LocalProfileLocationStore.Current.Directory;
                var folders=await Task.Run(()=>ProfileStorageTransfer.PreviousCopies(root));
                list.Children.Clear();
                if(folders.Length==0)list.Children.Add(T("No previous copies for this local folder.","Caption"));
                foreach(var folder in folders)
                {
                    list.Children.Add(T(folder.Path));
                    list.Children.Add(T($"{folder.Modified.ToLocalTime():yyyy-MM-dd HH:mm zzz} · {folder.Bytes:N0} bytes","Caption"));
                    list.Children.Add(Compact(AsyncButton("Delete",async()=>
                    {
                        if(!await ShowConfirmationPrompt("Delete this previous copy?",
                            $"Permanently remove this previous local profile copy?\n\n{folder.Path}","Delete previous copy"))return;
                        await Task.Run(()=>ProfileStorageTransfer.DeletePreviousCopy(root,folder));
                        await ReadCopies();
                    })));
                }
            }
            catch(Exception e)when(e is IOException or UnauthorizedAccessException)
            {
                list.Children.Clear();
                list.Children.Add(T("Previous copies could not be read. Check access to the profile folder.","Caption"));
            }
        }
        list.Loaded+=async(_,_)=>await ReadCopies();
        return list;
    }
}
