# 软件名称 ：CX Drop

软件功能：Windows通用平台（UWP）和其他系统互传文件

## 在Microsoft Store中查看
<a href="https://apps.microsoft.com/detail/9p1qtzpwjf12?referrer=appbadge&mode=full" target="_blank"  rel="noopener noreferrer">
	<img src="https://get.microsoft.com/images/zh-cn%20dark.svg" width="200"/>
</a>

## 直接安装
<a href="https://get.microsoft.com/installer/download/9p1qtzpwjf12?referrer=appbadge" target="_self" >
	<img src="https://get.microsoft.com/images/zh-cn%20dark.svg" width="200"/>
</a>

## 软件截图
<img width="122" height="265" alt="image" src="https://github.com/user-attachments/assets/7704bf75-239a-42e6-83e8-ce23eb63e4fc" />

图 1 WEB版界面 iPhone Safari iOS18.2

<img width="416" height="260" alt="image" src="https://github.com/user-attachments/assets/7becb868-0547-4835-8024-b4a697247c07" />

图 2 WEB版界面 Windows桌面  Edgehtml（左）IE11（右）

<img width="178" height="268" alt="image" src="https://github.com/user-attachments/assets/3df8e927-1cac-4d08-9c4b-8e4dad8d26e5" />

图 3 UWP版界面 Windows桌面<

<img width="153" height="272" alt="image" src="https://github.com/user-attachments/assets/77500ccd-0f00-4b50-ae66-ea65d3bbf7cc" />

图 4 UWP版界面 Windows移动端（演示设备为Lumia930）

## 系统要求

#### WEB端浏览器要求

最低测试到了安卓4.0的Webview，可以进行正常的上传和下载操作

IE11和edgehtml也可正常上传下载

主流浏览器都支持，部分java系统功能机浏览器不支持

#### UWP端系统要求

Windows10 10586及以上版本PC/Mobile  X86 X64 ARM

不支持Windows10 10240和Windows8.1

## 文件要求

可上传所有文件

支持应用程序内显示缩略图的图片为PNG和JPG（JPEG）


## UWP端软件界面：

### 主页

服务器启动状态 服务器状态：运行中/已停止

IP地址显示栏：用于显示本机IP地址和端口

#### 按钮1

##### 名称:启动/停止

功能：启动服务器/停止服务器
#### 按钮2
##### 	名称：资源管理器

功能：在WP手机上点击时启动资源管理器，在Windows电脑上点击弹出软件临时文件夹

#### 按钮3

##### 	名称：添加文件

功能：向软件的“文件中转箱内”添加WP手机（Windows电脑）的本地文件

#### 文件列表

##### 显示：复选框+文件图标（或图片缩略图）+文件名称/上传时间/上传大小

##### 复选框功能：选中该文件以进行进一步操作

##### 其余部份功能：便于识别文件

#### 按钮4

##### 	名称：保存选中文件

功能：保存文件列表中被复选框选中的文件到本地目录

#### 按钮5

##### 名称：删除选中文件

功能：删除文件列表中被复选框选中的文件

#### 按钮6

##### 	名称：清空临时文件

##### 	功能：清空文件列表并删除本地临时文件

##### 	特别说明：在点击此按钮时会出现警告弹窗，要求二次确认，以防止误点清除所有文件

#### 按钮7

##### 	名称：应用程序设置

##### 	功能：跳转到设置页

### 应用程序设置页

#### 设置项1

##### 名称：端口设置

##### 	功能：设置应用程序调用端口，（端口主页IP显示框冒号后面的数字）默认为8080，如果端口和其他软件冲突，请在此更改端口

#### 设置项2

##### 	名称：临时文件大小限制（MB）

##### 	功能：限制上传至中转站的临时文件的大小，默认为100

#### 按钮1

##### 	名称：保存

##### 	功能：保存以上的设置

#### 按钮2

##### 	名称：返回主页

##### 	功能：返回至软件主界面

#### 杂项信息

##### 	客户端版本

##### 	版权信息

## WEB端网页界面

#### 按钮1

##### 	名称：选择文件

##### 	功能：选择要发送至UWP端中转箱的文件或照片

#### 上传进度条

##### 	功能：用于指示上传进度

#### 按钮2

##### 	名称：上传

##### 	功能：将文件上传至客户端中转箱，并在中转箱列表和下方列表中共同显示

#### 文件列表

##### 显示：文件图标（或图片缩略图）+文件名称/上传时间/上传大小

功能：便于识别文件，单击文件名称可通过浏览器将中转站文件下载到本地，以达到文件传输的效果



