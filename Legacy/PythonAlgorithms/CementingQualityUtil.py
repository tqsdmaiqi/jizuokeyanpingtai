"""固井质量评价算法。

用途：基于固井质量图像或相关测井资料识别固井质量等级。
类型：测井解释 / 图像分类。
核心模型：PyTorch CNN。
输出：固井质量分类结果。
"""

import math
import os
import shutil
from os import path
from pathlib import Path
from urllib.parse import urlparse

import joblib
import numpy as np
import pandas as pd
import requests
from PIL import Image
from torch.utils.data import Dataset, DataLoader
import torch
import torch.nn as nn
from torchvision import transforms
import uuid

from .support import CementingQualityDataReq, KldDataAdapter, KldException, get_config, kld

device = torch.device("cuda" if torch.cuda.is_available() else "cpu")

class ImageDataset(Dataset):
    def __init__(self, image_paths, labels, transform=None):
        self.image_paths = image_paths
        self.labels = labels
        self.transform = transform

    def __len__(self):
        return len(self.image_paths)

    def __getitem__(self, idx):
        img_path = self.image_paths[idx]
        image = Image.open(img_path).convert('L')  # 灰度图
        if self.transform:
            image = self.transform(image)
        return image


class CNN(nn.Module):
    def __init__(self, num_classes):
        super(CNN, self).__init__()
        self.conv_layers = nn.Sequential(
            nn.Conv2d(1, 16, kernel_size=3, padding=1),
            nn.ReLU(),
            nn.MaxPool2d(kernel_size=2, stride=2),  # (16, 4, 83)

            nn.Conv2d(16, 32, kernel_size=3, padding=1),
            nn.ReLU(),
            nn.MaxPool2d(kernel_size=2, stride=2),  # (32, 2, 41)

            nn.Conv2d(32, 64, kernel_size=3, padding=1),
            nn.ReLU(),
            nn.MaxPool2d(kernel_size=(2, 2), stride=(2, 2)),  # (64, 1, 20)
        )
        self.fc_layers = nn.Sequential(
            nn.Flatten(),
            nn.Linear(64 * 1 * 20, 128),
            nn.ReLU(),
            nn.Dropout(0.5),
            nn.Linear(128, num_classes)
        )

    def forward(self, x):
        x = self.conv_layers(x)
        x = self.fc_layers(x)
        return x


class CementingQualityUtil(object):
    # def __init__(self,well_id,start_depth,end_depth,left_top_x,left_top_y,right_bottom_x,right_bottom_y):
    #     # self.well_id=well_id
    #     # self.start_depth=start_depth
    #     # self.end_depth=end_depth
    #     # self.left_top_x=left_top_x
    #     # self.left_top_y=left_top_y
    #     # self.right_bottom_x=right_bottom_x
    #     # self.right_bottom_y=right_bottom_y
    #     self.model_name="CementingQualityModel.pth"

    def __init__(self,token=None,data_region=None):
        self.model_name="CementingQualityModel.pth"
        self.label_scaler_name="CementingQualityModel_Label_Scaler.pkl"
        self.batch_size = 32
        self.token=token
        if data_region is None:
            cfg=get_config()
            self.data_region=cfg.kld_api.data_region
        else:
            self.data_region=data_region

    def get_depth_scale_manual(self,scale_img, start_depth, end_depth):
        pixels_per_meter = scale_img.height / (end_depth - start_depth)
        return pixels_per_meter

    def crop_region(self, img, region):
        return img.crop(region)

    def download_image(self, url, save_dir=".", custom_filename=None):
        """
        从指定 URL 下载图片并保存到本地。

        :param url: 图片的完整 URL（如 http://example.com/image.jpg）
        :param save_dir: 保存目录，默认为当前目录
        :param custom_filename: 自定义文件名（含扩展名），若不指定则从 URL 提取
        :return: 保存成功返回完整文件路径，失败返回 None
        """
        try:
            # 发送 GET 请求，设置 stream=True 便于处理大文件
            response = requests.get(url, stream=True, timeout=(3.05,300),verify=False)
            response.raise_for_status()  # 检查请求是否成功

            # 确定文件名
            if custom_filename:
                filename = custom_filename
            else:
                # 从 URL 中提取文件名，若无法提取则使用默认名
                parsed_url = urlparse(url)
                filename = os.path.basename(parsed_url.path)
                if not filename:
                    filename = "downloaded_image.jpg"
                # 若文件名不含扩展名，可尝试从 Content-Type 推断（此处省略，保持简单）

            # 确保保存目录存在
            os.makedirs(save_dir, exist_ok=True)
            file_path = os.path.join(save_dir, filename)

            # 将图片内容写入文件
            with open(file_path, "wb") as f:
                for chunk in response.iter_content(chunk_size=8192):
                    if chunk:  # 过滤空块
                        f.write(chunk)

            print(f"图片下载成功：{file_path}")
            return file_path

        except requests.exceptions.RequestException as e:
            print(f"网络请求错误：{e}")
        except IOError as e:
            print(f"文件写入错误：{e}")
        except Exception as e:
            print(f"未知错误：{e}")

        return None

    # def cut_right_by_depth(self, right_img, pixels_per_meter, start_depth, output_folder,
    #                        depth_interval=10, min_depth=None, max_depth=None):
    #     """
    #     按固定的深度间隔切割右侧图像
    #     :param depth_interval: 深度间隔（米），例如 10 表示每 10 米切一张图
    #     """
    #     os.makedirs(output_folder, exist_ok=True)
    #     img_h = right_img.height
    #
    #     # 确定深度切割范围（从起始深度向上取整到 interval 的倍数）
    #     if pixels_per_meter > 0:
    #         first_depth = np.ceil(start_depth / depth_interval) * depth_interval
    #         last_depth = np.floor((start_depth + img_h / pixels_per_meter) / depth_interval) * depth_interval
    #         depth_list = np.arange(first_depth, last_depth + depth_interval, depth_interval)
    #     else:
    #         # 如果深度随 Y 增加而减小，反向处理
    #         first_depth = np.floor(start_depth / depth_interval) * depth_interval
    #         last_depth = np.ceil((start_depth + img_h / pixels_per_meter) / depth_interval) * depth_interval
    #         depth_list = np.arange(first_depth, last_depth - depth_interval, -depth_interval)
    #
    #     count = 0
    #     for depth in depth_list:
    #         if min_depth is not None and depth + depth_interval < min_depth:
    #             continue
    #         if max_depth is not None and depth > max_depth:
    #             continue
    #
    #         y_top = (depth - start_depth) * pixels_per_meter
    #         y_bottom = (depth + depth_interval - start_depth) * pixels_per_meter
    #         y1 = int(min(y_top, y_bottom))
    #         y2 = int(max(y_top, y_bottom))
    #         if y1 >= img_h or y2 <= 0:
    #             continue
    #         y1 = max(0, y1)
    #         y2 = min(img_h, y2)
    #         if y2 - y1 < 1:
    #             continue
    #
    #         segment = right_img.crop((0, y1, right_img.width, y2))
    #         # 修改命名：仅使用起始深度
    #         filename = f"{int(depth)}.jpg"
    #         # filename = f"{int(depth)}_{int(depth+depth_interval)}m.jpg"
    #         output_path = os.path.join(output_folder, filename)
    #         segment.save(output_path)
    #         print(f"已保存: {output_path} (深度 {depth}-{depth + depth_interval} 米, 像素范围 [{y1}, {y2}])")
    #         count += 1
    #     print(f"切割完成，共保存 {count} 个文件")
    #
    #     return depth_list

    def cut_right_by_depth(self, right_img, pixels_per_meter, start_depth, output_folder,
                           depth_interval=10, min_depth=None, max_depth=None):
        os.makedirs(output_folder, exist_ok=True)
        img_h = right_img.height

        # 计算理论深度点（用于循环）
        if pixels_per_meter > 0:
            first_depth = np.ceil(start_depth / depth_interval) * depth_interval
            last_depth = np.floor((start_depth + img_h / pixels_per_meter) / depth_interval) * depth_interval
            depth_list = np.arange(first_depth, last_depth + depth_interval, depth_interval)
        else:
            first_depth = np.floor(start_depth / depth_interval) * depth_interval
            last_depth = np.ceil((start_depth + img_h / pixels_per_meter) / depth_interval) * depth_interval
            depth_list = np.arange(first_depth, last_depth - depth_interval, -depth_interval)

        actual_depths = []  # 新增：记录实际保存的深度
        for depth in depth_list:
            if min_depth is not None and depth + depth_interval < min_depth:
                continue
            if max_depth is not None and depth > max_depth:
                continue

            y_top = (depth - start_depth) * pixels_per_meter
            y_bottom = (depth + depth_interval - start_depth) * pixels_per_meter
            y1 = int(min(y_top, y_bottom))
            y2 = int(max(y_top, y_bottom))
            if y1 >= img_h or y2 <= 0:
                continue
            y1 = max(0, y1)
            y2 = min(img_h, y2)
            if y2 - y1 < 1:
                continue

            segment = right_img.crop((0, y1, right_img.width, y2))
            filename = f"{int(depth)}.jpg"
            output_path = os.path.join(output_folder, filename)
            segment.save(output_path)
            print(f"已保存: {output_path} (深度 {depth}-{depth + depth_interval} 米)")
            actual_depths.append(depth)  # 记录实际深度

        print(f"切割完成，共保存 {len(actual_depths)} 个文件")
        return actual_depths  # 返回实际深度列表

    def predict(self,cementingQualityDataReq:CementingQualityDataReq):
        cfg=get_config()
        model_path=path.join(cfg.model.path,self.model_name)
        if not path.exists(model_path):
            e=KldException("固井质量模型不存在，请确认参数是否正确",kld.ErrorCode.ResourceNotFound.value)
            raise e

        label_scaler_path=path.join(cfg.model.path,self.label_scaler_name)
        if not path.exists(label_scaler_path):
            e = KldException("固井质量标签模型不存在，请确认参数是否正确", kld.ErrorCode.ResourceNotFound.value)
            raise e

        x_scaler = joblib.load(label_scaler_path)

        model = CNN(len(x_scaler.classes_)).to(device)
        model.load_state_dict(torch.load(model_path))
        model.eval()


        adapter = KldDataAdapter(self.token, self.data_region)
        download_url = adapter.get_file_download_data(cementingQualityDataReq.fileId)

        temp_folder_name=uuid.uuid4()
        temp_folder=path.join(cfg.model.temp,str(temp_folder_name))

        file_path = self.download_image(download_url,temp_folder)
        if file_path is None:
            shutil.rmtree(temp_folder, ignore_errors=True)
            e=KldException("下载固井质量照片失败，请重试",kld.ErrorCode.NetworkError)
            raise e
        # file_path=r"data/训练井.bmp"

        region_right_coord = (cementingQualityDataReq.leftTopX, cementingQualityDataReq.leftTopY, cementingQualityDataReq.rightBottomX, cementingQualityDataReq.rightBottomY)  # 右侧图像区域
        output_folder = path.join(temp_folder,"cut")

        DEPTH_INTERVAL = 1  # 切割间隔（米）

        with Image.open(file_path) as img:
            right_img = self.crop_region(img, region_right_coord)
            pixels_per_meter = self.get_depth_scale_manual(right_img, cementingQualityDataReq.startDepth, cementingQualityDataReq.endDepth)
            print(f"标定结果: 每米 {pixels_per_meter:.2f} 像素")

            # 获取实际保存的深度列表
            depth_list = self.cut_right_by_depth(
                right_img, pixels_per_meter, cementingQualityDataReq.startDepth, output_folder,
                depth_interval=DEPTH_INTERVAL,
                min_depth=cementingQualityDataReq.startDepth, max_depth=cementingQualityDataReq.endDepth
            )

        # 固定图像尺寸为模型训练时使用的尺寸（8×160）
        transform = transforms.Compose([
            transforms.Resize((8, 160)),
            transforms.ToTensor(),
            transforms.Normalize(mean=[0.5], std=[0.5])
        ])

        picture_extensions = ['.jpg']
        picture_path = Path(output_folder)
        picture_files = [f for f in picture_path.iterdir()
                         if f.is_file() and f.suffix.lower() in picture_extensions]
        picture_files = sorted(picture_files)  # 按文件名排序，与 depth_list 顺序一致

        # 注意：这里传入的 labels 为 None，因为预测时不需要
        full_dataset = ImageDataset(picture_files, None, transform=transform)
        data_loader = DataLoader(full_dataset, batch_size=self.batch_size, shuffle=False)  # 关闭 shuffle

        predicts = []
        with torch.no_grad():
            for images in data_loader:
                images = images.to(device)
                outputs = model(images)
                _, predicted = torch.max(outputs, 1)
                predicts.extend(predicted.cpu().numpy())

        shutil.rmtree(temp_folder, ignore_errors=True)

        # 将预测的类别索引转换为原始标签
        result = x_scaler.inverse_transform(predicts)

        # 构建结果 DataFrame
        df = pd.DataFrame()
        df["Depth"] = depth_list  # 使用实际保存的深度列表
        df["固井质量"] = result
        return df
